using System.Text.Json;
using System.Text.Json.Nodes;

namespace RudderStack.AI.TestKit;

/// <summary>Pause and resume ops (FIXTURE-FORMAT.md, "Pause segments fixture" and the pause review operations).</summary>
public static partial class CoreOps
{
    private const string PausedKey = "pause.interaction";
    private const string DriverKey = "pause.driver";
    private const string SavedKey = "pause.saved";

    // What a pause-segments case needs besides the SDK: the hooks the steps run inside, and the errors the SDK reported.
    private sealed class PauseDriver
    {
        private readonly object gate = new();
        internal List<string> Errors { get; } = [];

        internal List<string?> ErrorReasons { get; } = [];

        internal List<string> Failures { get; } = [];

        internal List<(string Text, JsonElement Steps)> Redactors { get; } = [];

        internal JsonElement? OnHook { get; set; }

        internal int Attempts;

        internal volatile bool Blocking;

        internal ManualResetEventSlim Entered { get; } = new();

        internal ManualResetEventSlim Release { get; } = new();

        internal int PricingWaitMs { get; set; } = 5000;

        internal Dictionary<string, object?>? Context { get; set; }

        internal string? Cookies { get; set; }

        internal void Fail(string message)
        {
            lock (gate) Failures.Add(message);
        }

        internal void Reported(ErrorInfo info)
        {
            lock (gate)
            {
                Errors.Add(info.Kind.ToWire());
                ErrorReasons.Add(info.Reason);
            }
        }

        // Steps a hook runs, in the hook's own thread; what they throw goes back into the SDK, and is kept for the check.
        internal void Run(StepContext ctx, JsonElement steps)
        {
            try
            {
                ctx.RunStepsAsync(steps).GetAwaiter().GetResult();
            }
            catch (Exception ex)
            {
                Fail(ex.Message);
                throw;
            }
        }
    }

    private static PauseDriver Driver(StepContext ctx)
    {
        lock (ctx.State)
        {
            if (!ctx.State.TryGetValue(DriverKey, out var d))
            {
                ctx.State[DriverKey] = d = new PauseDriver();
            }
            return (PauseDriver)d!;
        }
    }

    private static bool IsPauseCase(StepContext ctx) =>
        ctx.Case.Json.TryGetProperty("expected", out var e) && e.ValueKind == JsonValueKind.Object;

    private static Dictionary<string, string> Saved(StepContext ctx)
    {
        lock (ctx.State)
        {
            if (!ctx.State.TryGetValue(SavedKey, out var s)) ctx.State[SavedKey] = s = new Dictionary<string, string>(StringComparer.Ordinal);
            return (Dictionary<string, string>)s!;
        }
    }

    // The hooks every pause-segments case runs with; other cases keep the SDK's defaults.
    private static void ConfigurePause(StepContext ctx, AIOptions o)
    {
        if (!IsPauseCase(ctx)) return;
        var d = Driver(ctx);
        o.OnError = (_, info) => d.Reported(info);
        o.RedactHook = text =>
        {
            JsonElement? steps = null;
            lock (d.Redactors)
            {
                var at = d.Redactors.FindIndex(r => r.Text == text);
                if (at >= 0)
                {
                    steps = d.Redactors[at].Steps;
                    d.Redactors.RemoveAt(at);
                }
            }
            if (steps is { } run) d.Run(ctx, run);
            return text;
        };
    }

    private static bool PauseConfig(StepContext ctx, AIOptions o, JsonProperty p)
    {
        var d = Driver(ctx);
        switch (p.Name)
        {
            case "max_calls_per_interaction":
                o.Limits = o.Limits with { MaxCallsPerInteraction = p.Value.GetInt32() };
                return true;
            case "pricing_wait_ms":
                d.PricingWaitMs = p.Value.GetInt32();
                return true;
            case "context":
                d.Context = Map(JsonSerializer.SerializeToElement(new { context = p.Value }), "context");
                return true;
            case "cookies":
                d.Cookies = p.Value.GetString();
                return true;
            default:
                return false;
        }
    }

    // The fixture's deliberately side-effecting hook: input tokens times the rate (times the BYOK multiplier), after the
    // step list of its invocation ran inside it.
    private static CreditsFunc RateCredits(StepContext ctx, JsonElement c)
    {
        var d = Driver(ctx);
        var rate = c.GetProperty("per_input_token").GetDecimal();
        var byok = c.TryGetProperty("byok_multiplier", out var m) ? m.GetDecimal() : 1;
        if (c.TryGetProperty("on_hook", out var onHook)) d.OnHook = onHook.Clone();
        return input =>
        {
            if (d.Blocking)
            {
                d.Entered.Set();
                d.Release.Wait();
            }
            var invocation = Interlocked.Increment(ref d.Attempts) - 1;
            if (d.OnHook is { ValueKind: JsonValueKind.Array } lists && invocation < lists.GetArrayLength()) d.Run(ctx, lists[invocation]);
            return input.InputTokens * rate * (input.Byok == true ? byok : 1);
        };
    }

    private static PausedInteraction? Resumed(StepContext ctx, JsonElement value)
    {
        var json = value.ValueKind == JsonValueKind.String
            ? Saved(ctx).GetValueOrDefault(value.GetString() ?? "")
                ?? throw new InvalidOperationException($"resume {value.GetString()}: no pause saved it")
            : value.GetRawText();
        return PausedInteraction.ParseOrWarn(json);
    }

    private static void RegisterPause(OpRegistry ops)
    {
        ops.UseObjectExpectation(BeginPause, CheckPause);
        ops.Register(
            "pause",
            [
                "reason", "response_text", "extra_properties", "save_as", "drop_keys", "json", "refused", "pending_call_overrides",
                "pending_call_omit", "snapshot_match", "pending_call_match", "snapshot_omit", "resume_context", "resume_capture_content",
            ],
            Sync(PauseStep));
        ops.Register("resume", [], Sync((ctx, _) => Current(ctx).Resume()));
        ops.Register("bind_paused", [], async (ctx, step) =>
        {
            var interaction = Current(ctx);
            await foreach (var item in interaction.Bind(PausedStream(interaction)).ConfigureAwait(false)) _ = item;
            Send(ctx);
        });
        ops.Register(
            "buffer_call",
            [
                "provider", "model", "requested_model", "input_tokens", "output_tokens", "reasoning_tokens", "cached_input_tokens",
                "cache_write_tokens", "cache_write_1h_tokens", "service_tier", "server_tool_calls", "cost_usd", "call_count",
                "error_count", "agent_name", "response_id", "finish_reason", "error_type", "usage_known", "credits", "call_purpose",
                "fallback_used", "byok", "timing", "input_messages", "output_text", "output_tool_calls", "reenter_end",
            ],
            Sync((ctx, s) =>
            {
                var interaction = Current(ctx);
                var call = Call(s);
                var reenter = Bool(s, "reenter_end") == true;
                interaction.OnBeforeEnd(() =>
                {
                    interaction.RecordCall(call);
                    if (reenter) interaction.End(new EndOptions { Status = "error" });
                });
            }));
        ops.Register("on_event", ["event", "steps"], Sync((ctx, s) =>
        {
            var steps = s.GetProperty("steps").Clone();
            var d = Driver(ctx);
            ((HookedRecorder)ctx.State[RecorderKey]!).OnNext(Text(s, "event")!, () => d.Run(ctx, steps));
        }));
        ops.Register("on_redact", ["text", "steps"], Sync((ctx, s) =>
        {
            var d = Driver(ctx);
            lock (d.Redactors) d.Redactors.Add((Text(s, "text")!, s.GetProperty("steps").Clone()));
        }));
        ops.Register("pricing_wait", ["provider", "model", "input_tokens"], async (ctx, s) =>
        {
            var d = Driver(ctx);
            var interaction = Current(ctx);
            InteractionRegistry.PricingWait = TimeSpan.FromMilliseconds(d.PricingWaitMs);
            d.Blocking = true;
            var call = new LlmCall { Provider = Text(s, "provider"), Model = Text(s, "model"), InputTokens = Int(s, "input_tokens") ?? 0 };
            var worker = Task.Run(() => interaction.RecordCall(call));
            try
            {
                if (!d.Entered.Wait(TimeSpan.FromSeconds(10))) throw new InvalidOperationException("the pricing hook never ran");
                // Pause is called from a pool thread: a test thread may carry a SynchronizationContext, which refuses at once.
                var snapshot = await Task.Run(() => interaction.Pause()).ConfigureAwait(false);
                if (snapshot is not null || interaction.IsPaused) throw new InvalidOperationException("the pricing bound paused");
            }
            finally
            {
                d.Release.Set();
                await worker.ConfigureAwait(false);
                d.Blocking = false;
            }
            Send(ctx);
        });
    }

    // Pauses, then waits for the consumer's next read: the bound stream ends while the run stays paused.
    private static async IAsyncEnumerable<string> PausedStream(Interaction interaction)
    {
        interaction.Pause();
        await Task.CompletedTask.ConfigureAwait(false);
        yield return "approval";
    }

    private static Task BeginPause(StepContext ctx, JsonElement config)
    {
        var d = Driver(ctx);
        ctx.State[PausedKey] = RudderStackAI.StartInteraction(new InteractionOptions
        {
            UserId = "u",
            Context = d.Context,
            CookieHeader = d.Cookies,
            IdentityFromCookies = d.Cookies is null ? null : true,
        });
        return Task.CompletedTask;
    }

    private static void PauseStep(StepContext ctx, JsonElement s)
    {
        var interaction = Current(ctx);
        var snapshot = interaction.Pause(new PauseOptions
        {
            Reason = Text(s, "reason"),
            ResponseText = Text(s, "response_text"),
            ExtraProperties = Map(s, "extra_properties"),
        });
        if (Bool(s, "refused") == true && (snapshot is not null || interaction.IsPaused))
        {
            throw new InvalidOperationException("a refused pause paused");
        }
        if (snapshot is null) return;
        if (Text(s, "save_as") is { } name)
        {
            var saved = (JsonObject)JsonNode.Parse(snapshot.ToJson(), documentOptions: Deep)!;
            if (s.TryGetProperty("drop_keys", out var drop))
            {
                foreach (var key in drop.EnumerateArray()) saved.Remove(key.GetString()!);
            }
            Saved(ctx)[name] = saved.ToJsonString(DeepWrite);
        }
        if (Bool(s, "json") != true) return;

        var d = Driver(ctx);
        var stored = (JsonObject)JsonNode.Parse(snapshot.ToJson(), documentOptions: Deep)!;
        if (s.TryGetProperty("snapshot_match", out var snapshotMatch)) ExpectKeys("snapshot", stored, snapshotMatch);
        if (s.TryGetProperty("pending_call_match", out var callMatch)) ExpectKeys("pending call", OnePending(stored), callMatch);
        if (s.TryGetProperty("pending_call_overrides", out var overrides))
        {
            var pending = OnePending(stored);
            foreach (var p in overrides.EnumerateObject()) pending[p.Name] = JsonNode.Parse(p.Value.GetRawText());
        }
        if (s.TryGetProperty("pending_call_omit", out var omit))
        {
            var pending = OnePending(stored);
            foreach (var key in omit.EnumerateArray()) pending.Remove(key.GetString()!);
        }
        if (s.TryGetProperty("snapshot_omit", out var snapshotOmit))
        {
            foreach (var key in snapshotOmit.EnumerateArray()) stored.Remove(key.GetString()!);
        }
        // The restoring request may carry cookies too: a restore ignores them.
        ctx.State[PausedKey] = RudderStackAI.StartInteraction(new InteractionOptions
        {
            Resume = PausedInteraction.ParseOrWarn(stored.ToJsonString(DeepWrite)),
            Context = s.TryGetProperty("resume_context", out var rc) ? Map(JsonSerializer.SerializeToElement(new { context = rc }), "context") : null,
            CaptureContent = Bool(s, "resume_capture_content") is { } capture ? CaptureContentPolicy.FromBoolean(capture) : null,
            CookieHeader = d.Cookies,
            IdentityFromCookies = d.Cookies is null ? null : true,
        });
    }

    private static readonly JsonDocumentOptions Deep = new() { MaxDepth = 256 };
    private static readonly JsonSerializerOptions DeepWrite = new() { MaxDepth = 256 };

    // Each wanted key deep-equals the actual one; null means the key is absent.
    private static void ExpectKeys(string what, JsonObject actual, JsonElement want)
    {
        var problems = KeyDifferences(what, actual, want);
        if (problems.Count > 0) throw new InvalidOperationException(string.Join(Environment.NewLine, problems));
    }

    private static List<string> KeyDifferences(string what, JsonObject? actual, JsonElement want)
    {
        var problems = new List<string>();
        foreach (var p in want.EnumerateObject())
        {
            var has = actual is not null && actual.ContainsKey(p.Name);
            if (p.Value.ValueKind == JsonValueKind.Null)
            {
                if (has) problems.Add($"{what}.{p.Name}: expected it absent");
            }
            else if (!has)
            {
                problems.Add($"{what}.{p.Name}: expected {p.Value.GetRawText()}, got (absent)");
            }
            else
            {
                problems.AddRange(JsonDiff.Differences(p.Value, JsonSerializer.SerializeToElement(actual![p.Name], DeepWrite), exactNumbers: false)
                    .Select(difference => $"{what}.{p.Name}: {difference}"));
            }
        }
        return problems;
    }

    private static JsonObject OnePending(JsonObject snapshot)
    {
        if (snapshot["pending_calls"] is not JsonArray { Count: 1 } calls || calls[0] is not JsonObject call)
        {
            throw new InvalidOperationException("expected exactly one pending call");
        }
        return call;
    }

    private static List<string> CheckPause(StepContext ctx, JsonElement expected)
    {
        var d = Driver(ctx);
        var problems = new List<string>();
        foreach (var failure in d.Failures) problems.Add("a step inside a hook failed: " + failure);

        var events = ctx.Events;
        var segments = events.Where(e => e.Event == "ai_response_received").ToList();
        var callEvents = events.Where(e => e.Event == "ai_llm_response_received").ToList();
        var want = expected.GetProperty("segments");
        if (want.GetArrayLength() != segments.Count) problems.Add($"segments: expected {want.GetArrayLength()}, got {segments.Count}");
        for (var n = 0; n < Math.Min(want.GetArrayLength(), segments.Count); n++)
        {
            problems.AddRange(Subset(want[n], JsonSerializer.SerializeToElement(segments[n].Properties), $"segments[{n}]"));
        }

        var inputs = callEvents.Select(e => e.Properties["input_tokens"]?.ToJsonString() ?? "null").ToList();
        var wantInputs = expected.GetProperty("call_events").EnumerateArray().Select(e => e.GetRawText()).ToList();
        if (!inputs.SequenceEqual(wantInputs)) problems.Add($"call_events: expected [{string.Join(",", wantInputs)}], got [{string.Join(",", inputs)}]");

        Lined("segment_contexts", segments.Select(e => e.Context).ToList());
        Lined("call_event_contexts", callEvents.Select(e => e.Context).ToList());
        Lined("call_event_properties", callEvents.Select(e => e.Properties).ToList());
        void Lined(string key, List<JsonObject> actual)
        {
            if (!expected.TryGetProperty(key, out var list)) return;
            for (var n = 0; n < list.GetArrayLength(); n++)
            {
                problems.AddRange(KeyDifferences($"{key}[{n}]", n < actual.Count ? actual[n] : null, list[n]));
            }
        }

        var errors = expected.TryGetProperty("errors", out var e1) ? e1.EnumerateArray().Select(e => e.GetString()).ToList() : [];
        if (!d.Errors.SequenceEqual(errors)) problems.Add($"errors: expected [{string.Join(",", errors)}], got [{string.Join(",", d.Errors)}]");
        if (expected.TryGetProperty("error_reasons", out var reasons))
        {
            var wantReasons = reasons.EnumerateArray().Select(e => e.ValueKind == JsonValueKind.Null ? null : e.GetString()).ToList();
            if (!d.ErrorReasons.SequenceEqual(wantReasons)) problems.Add($"error_reasons: expected [{string.Join(",", wantReasons)}], got [{string.Join(",", d.ErrorReasons)}]");
        }

        if (expected.TryGetProperty("call_credits", out var credits))
        {
            var actualCredits = callEvents.Select(e => e.Properties["credits"]).ToList();
            var wantCredits = credits.EnumerateArray().ToList();
            if (actualCredits.Count != wantCredits.Count) problems.Add($"call_credits: expected {wantCredits.Count} entries, got {actualCredits.Count}");
            for (var n = 0; n < Math.Min(actualCredits.Count, wantCredits.Count); n++)
            {
                var got = actualCredits[n] is null ? default : JsonSerializer.SerializeToElement(actualCredits[n]);
                var w = wantCredits[n];
                var same = w.ValueKind == JsonValueKind.Null ? actualCredits[n] is null : actualCredits[n] is not null && JsonDiff.Differences(w, got, false).Count == 0;
                if (!same) problems.Add($"call_credits[{n}]: expected {w.GetRawText()}, got {actualCredits[n]?.ToJsonString() ?? "(absent)"}");
            }
            if (wantCredits.Any(c => c.ValueKind == JsonValueKind.Null) && segments.Any(s => s.Properties.ContainsKey("total_credits")))
            {
                problems.Add("call_credits has null entries, so no segment may carry total_credits");
            }
        }

        var tools = events.Where(e => !e.Event.StartsWith("ai_", StringComparison.Ordinal)).Select(e => new JsonObject
        {
            ["event"] = e.Event,
            ["tool_call_id"] = e.Properties["tool_call_id"]?.DeepClone(),
            ["tool_status"] = e.Properties["tool_status"]?.DeepClone(),
        }).ToList();
        var wantTools = expected.GetProperty("tool_events");
        if (wantTools.GetArrayLength() != tools.Count) problems.Add($"tool_events: expected {wantTools.GetArrayLength()}, got {tools.Count}: {string.Join(",", tools.Select(t => t.ToJsonString()))}");
        for (var n = 0; n < Math.Min(wantTools.GetArrayLength(), tools.Count); n++)
        {
            problems.AddRange(JsonDiff.Differences(wantTools[n], JsonSerializer.SerializeToElement(tools[n]), false).Select(x => $"tool_events[{n}]: {x}"));
        }
        return problems;
    }

    // toMatchObject: every key of the wanted object (recursively) is in the actual one; arrays match item by item.
    private static List<string> Subset(JsonElement want, JsonElement got, string path)
    {
        var problems = new List<string>();
        SubsetWalk(want, got, path, problems);
        return problems;
    }

    private static void SubsetWalk(JsonElement want, JsonElement got, string path, List<string> problems)
    {
        switch (want.ValueKind, got.ValueKind)
        {
            case (JsonValueKind.Object, JsonValueKind.Object):
                foreach (var p in want.EnumerateObject())
                {
                    if (got.TryGetProperty(p.Name, out var g)) SubsetWalk(p.Value, g, path + "." + p.Name, problems);
                    else problems.Add($"{path}.{p.Name}: expected {p.Value.GetRawText()}, got (absent)");
                }
                return;
            case (JsonValueKind.Array, JsonValueKind.Array):
                if (want.GetArrayLength() != got.GetArrayLength())
                {
                    problems.Add($"{path}: expected {want.GetArrayLength()} items, got {got.GetArrayLength()}");
                    return;
                }
                for (var i = 0; i < want.GetArrayLength(); i++) SubsetWalk(want[i], got[i], $"{path}[{i}]", problems);
                return;
            default:
                problems.AddRange(JsonDiff.Differences(want, got, false).Select(x => $"{path}: {x}"));
                return;
        }
    }
}
