using System.Text.Json;
using RudderStack.AI.Testing;

namespace RudderStack.AI.TestKit;

/// <summary>
/// The core scenario ops (FIXTURE-FORMAT.md, "steps"): interactions, contexts and what is recorded into them, prices,
/// and the case <c>config</c>. Events go to a <see cref="Recorder"/> and reach <see cref="StepContext.Events"/> after
/// each step.
/// </summary>
public static partial class CoreOps
{
    private const string RecorderKey = "core.recorder";
    private const string SentKey = "core.sent";

    /// <summary>A registry with the core ops and the config applier.</summary>
    public static OpRegistry Registry()
    {
        var ops = new OpRegistry();
        Register(ops);
        return ops;
    }

    /// <summary>Registers the core ops and the config applier on <paramref name="ops"/>.</summary>
    /// <param name="ops">The registry.</param>
    public static void Register(OpRegistry ops)
    {
        ArgumentNullException.ThrowIfNull(ops);
        ops.UseConfigApplier(ApplyConfig);
        RegisterSpans(ops);
        ops.Register("interaction", ["options", "steps", "expect_error"], InteractionStep);
        ops.Register("context", ["values", "steps"], ContextStep);
        ops.Register(
            "record_call",
            [
                "provider", "model", "requested_model", "input_tokens", "output_tokens", "reasoning_tokens", "cached_input_tokens",
                "cache_write_tokens", "cache_write_1h_tokens", "service_tier", "server_tool_calls", "cost_usd", "call_count",
                "error_count", "agent_name", "response_id", "finish_reason", "error_type", "usage_known", "credits", "call_purpose",
                "fallback_used", "byok", "timing", "input_messages", "output_text", "output_tool_calls", "source", "span_id",
                "parent_span_id", "started_ms", "ended_ms",
            ],
            Sync((ctx, s) => Current(ctx).RecordCall(Call(s))));
        ops.Register("record_tool_call", ["count", "calls"], Sync((ctx, s) =>
        {
            if (Int(s, "count") is { } count) Current(ctx).RecordToolCall((int)count);
            if (s.TryGetProperty("calls", out var calls))
            {
                foreach (var c in calls.EnumerateArray()) Current(ctx).RecordToolCall(Tool(c));
            }
        }));
        ops.Register("record_tool_result", ["id", "result", "error", "error_type", "duration_ms"], Sync((ctx, s) =>
        {
            // The pause-segments fixture writes the outcome on the step; the scenarios nest it in `result`.
            var flat = ctx.Fixture.StartsWith("pause-segments", StringComparison.Ordinal);
            var r = flat ? s : s.TryGetProperty("result", out var v) && v.ValueKind == JsonValueKind.Object ? v : default;
            Current(ctx).RecordToolResult(new ToolResult
            {
                Id = Text(s, "id"),
                Error = Bool(r, "error"),
                ErrorType = Text(r, "error_type"),
                DurationMs = Number(r, "duration_ms"),
                Result = Observed(r, "result"),
            });
        }));
        ops.Register("record_compaction", ["count"], Sync((ctx, s) => Current(ctx).RecordCompaction((int)(Int(s, "count") ?? 1))));
        ops.Register("set_intent", ["value"], Sync((ctx, s) => Current(ctx).SetIntent(Text(s, "value")!)));
        ops.Register("set_outcome", ["value"], Sync((ctx, s) => Current(ctx).SetOutcome(Text(s, "value")!)));
        ops.Register("set_confidence", ["value"], Sync((ctx, s) => Current(ctx).SetConfidence(Text(s, "value")!)));
        ops.Register(
            "end",
            ["response_text", "extra_properties", "status", "error_type", "pause_reason", "block_reason", "client_disconnected"],
            Sync((ctx, s) => Current(ctx).End(new EndOptions
            {
                ResponseText = Text(s, "response_text"),
                ExtraProperties = Map(s, "extra_properties"),
                Status = Text(s, "status"),
                ErrorType = Text(s, "error_type"),
                PauseReason = Text(s, "pause_reason"),
                BlockReason = Text(s, "block_reason"),
                ClientDisconnected = Bool(s, "client_disconnected"),
            })));
        ops.Register("raise", ["message", "retry_error"], (_, s) => throw Raised(s));
        ops.Register(
            "register_price",
            [
                "model", "provider", "input_per_mtok", "output_per_mtok", "cached_input_per_mtok", "cache_write_per_mtok",
                "cache_write_1h_per_mtok", "tier_multipliers", "long_context", "server_tool_per_call",
            ],
            Sync((_, s) => RudderStackAI.RegisterPrice(Text(s, "model")!, Price(s))));
        ops.Register("configure_prices", ["prices"], Sync((_, s) =>
            RudderStackAI.Configure(o => o.Prices = s.GetProperty("prices").EnumerateObject().ToDictionary(p => p.Name, p => Price(p.Value)))));
        ops.Register("clear_prices", [], Sync((_, _) => RudderStackAI.ClearPrices()));
        RegisterPause(ops);
        RegisterEvents(ops);
        RegisterTasks(ops);
    }

    /// <summary>A <c>capture_content</c> value (a boolean or a snake_case policy object) as the typed policy.</summary>
    /// <param name="value">The fixture value.</param>
    /// <returns>The policy; null for JSON null.</returns>
    /// <exception cref="InvalidOperationException">A key with no .NET option.</exception>
    public static CaptureContentPolicy? CapturePolicy(JsonElement value)
    {
        switch (value.ValueKind)
        {
            case JsonValueKind.Null:
                return null;
            case JsonValueKind.True or JsonValueKind.False:
                return CaptureContentPolicy.FromBoolean(value.GetBoolean());
            case JsonValueKind.Object:
                var policy = new CaptureContentPolicy();
                foreach (var p in value.EnumerateObject())
                {
                    policy = p.Name switch
                    {
                        "default" => policy with { Default = p.Value.GetBoolean() },
                        "answer_text" => policy with { AnswerText = p.Value.GetBoolean() },
                        "llm_calls" => policy with { LlmCalls = p.Value.GetBoolean() },
                        "feedback_text" => policy with { FeedbackText = p.Value.GetBoolean() },
                        "score_explanation" => policy with { ScoreExplanation = p.Value.GetBoolean() },
                        "call_reason" => policy with { CallReason = p.Value.GetBoolean() },
                        "error_message" => policy with { ErrorMessage = p.Value.GetBoolean() },
                        "intent_summary" => policy with { IntentSummary = p.Value.GetBoolean() },
                        "spans" => policy with { Spans = SpanPolicy(p.Value) },
                        _ => throw new InvalidOperationException($"capture_content key {p.Name} has no .NET option"),
                    };
                }
                return policy;
            default:
                throw new InvalidOperationException($"capture_content {value.ValueKind} has no .NET option");
        }
    }

    private static SpanCapturePolicy SpanPolicy(JsonElement value)
    {
        if (value.ValueKind is JsonValueKind.True or JsonValueKind.False) return SpanCapturePolicy.FromBoolean(value.GetBoolean());
        var policy = new SpanCapturePolicy();
        foreach (var p in value.EnumerateObject())
        {
            policy = p.Name switch
            {
                "default" => policy with { Default = p.Value.GetBoolean() },
                "messages" => policy with { Messages = p.Value.GetBoolean() },
                "tool_calls" => policy with { ToolCalls = p.Value.GetBoolean() },
                "http" => policy with { Http = p.Value.GetBoolean() },
                _ => throw new InvalidOperationException($"capture_content.spans key {p.Name} has no .NET option"),
            };
        }
        return policy;
    }

    private static Task ApplyConfig(StepContext ctx, JsonElement config)
    {
        var recorder = new HookedRecorder();
        ctx.State[RecorderKey] = recorder;
        ctx.State[SentKey] = 0;
        RudderStackAI.Configure(o =>
        {
            o.Analytics = recorder;
            ConfigurePause(ctx, o);
            foreach (var p in config.EnumerateObject())
            {
                switch (p.Name)
                {
                    case "capture_content":
                        o.CaptureContent = CapturePolicy(p.Value) ?? CaptureContentPolicy.None;
                        break;
                    case "emit_llm_calls":
                        o.EmitLlmCalls = p.Value.GetBoolean();
                        break;
                    case "emit_spans":
                        o.EmitSpans = p.Value.GetBoolean();
                        break;
                    case "emit_task_started":
                        o.EmitTaskStarted = p.Value.GetBoolean();
                        break;
                    case "tool_breakdown":
                        o.ToolBreakdown = p.Value.GetBoolean();
                        break;
                    case "identity_from_cookies":
                        o.IdentityFromCookies = p.Value.GetBoolean();
                        break;
                    case "default_prices":
                        o.DefaultPrices = p.Value.GetBoolean();
                        break;
                    case "prefer_registered_prices":
                        o.PreferRegisteredPrices = p.Value.GetBoolean();
                        break;
                    case "clock":
                        UseClock(ctx, p.Value);
                        break;
                    case "ids":
                        UseIds(p.Value);
                        break;
                    case "redact":
                        o.Redact = p.Value.GetBoolean();
                        break;
                    case "server_feedback":
                        o.ServerFeedback = p.Value.GetBoolean();
                        break;
                    case "azure_deployment_models":
                        o.AzureDeploymentModels = p.Value.EnumerateObject().ToDictionary(m => m.Name, m => m.Value.GetString()!);
                        break;
                    case "event_rules":
                        o.EventRules = p.Value.GetProperty("tools").EnumerateObject().ToDictionary(t => t.Name, t => Rule(t.Value));
                        break;
                    case "credits":
                        o.Credits = Credits(ctx, p.Value);
                        break;
                    case "classifier":
                        o.Classifier = Classifier(p.Value);
                        break;
                    case "evaluator":
                        o.Evaluator = Evaluator(p.Value);
                        break;
                    default:
                        if (!PauseConfig(ctx, o, p)) throw new InvalidOperationException($"config {p.Name} has no .NET driver");
                        break;
                }
            }
        });
        return Task.CompletedTask;
    }

    private static async Task InteractionStep(StepContext ctx, JsonElement step)
    {
        try
        {
            await RudderStackAI.RunInteractionAsync(Options(ctx, step.GetProperty("options")), interaction =>
            {
                ctx.State[LastKey] = (interaction.Id, interaction.ConversationId);
                ctx.Interactions[interaction.Id] = interaction;
                return ctx.RunStepsAsync(Steps(step));
            }).ConfigureAwait(false);
        }
        catch (Exception) when (step.TryGetProperty("expect_error", out var expected) && expected.ValueKind == JsonValueKind.True)
        {
        }
        await RudderStackAI.FlushAsync().ConfigureAwait(false);
        Send(ctx);
    }

    private static async Task ContextStep(StepContext ctx, JsonElement step)
    {
        var v = step.GetProperty("values");
        var (cookies, header) = Cookies(v);
        using (RudderStackAI.UseContext(new AIContextValues
        {
            UserId = Text(v, "user_id"),
            AnonymousId = Text(v, "anonymous_id"),
            ConversationId = Text(v, "conversation_id"),
            Feature = Text(v, "feature"),
            Surface = Text(v, "surface"),
            AccountId = Text(v, "account_id"),
            OnBehalfOf = Text(v, "on_behalf_of"),
            AgentVersion = Text(v, "agent_version"),
            Variant = Text(v, "variant"),
            Context = Map(v, "context"),
            Cookies = cookies,
            CookieHeader = header,
        }))
        {
            await ctx.RunStepsAsync(Steps(step)).ConfigureAwait(false);
        }
        await RudderStackAI.FlushAsync().ConfigureAwait(false);
        Send(ctx);
    }

    // Every key a fixture sets must be read below; one that is not has no .NET driver.
    private static InteractionOptions Options(StepContext ctx, JsonElement o)
    {
        var read = new HashSet<string>(StringComparer.Ordinal);
        string Key(string key)
        {
            read.Add(key);
            return key;
        }
        var (cookies, header) = Cookies(o);
        read.Add("cookies");
        var options = new InteractionOptions
        {
            UserId = Text(o, Key("user_id")),
            AnonymousId = Text(o, Key("anonymous_id")),
            ConversationId = Text(o, Key("conversation_id")),
            InteractionId = Text(o, Key("interaction_id")),
            Feature = Text(o, Key("feature")),
            Intent = Text(o, Key("intent")),
            TraceId = Text(o, Key("trace_id")),
            InputMethod = Text(o, Key("input_method")),
            PromptText = Text(o, Key("prompt_text")),
            Trigger = Text(o, Key("trigger")),
            AccountId = Text(o, Key("account_id")),
            OnBehalfOf = Text(o, Key("on_behalf_of")),
            TriggerSource = Text(o, Key("trigger_source")),
            TaskName = Text(o, Key("task_name")),
            ParentInteractionId = Text(o, Key("parent_interaction_id")),
            ToolBreakdown = Bool(o, Key("tool_breakdown")),
            Cookies = cookies,
            CookieHeader = header,
            IdentityFromCookies = Bool(o, Key("identity_from_cookies")),
            Classify = Bool(o, Key("classify")),
            OneShot = Bool(o, Key("one_shot")) ?? false,
            Surface = Text(o, Key("surface")),
            TriggerEventId = Text(o, Key("trigger_event_id")),
            AttachmentCount = Int(o, Key("attachment_count")) is { } n ? (int)n : null,
            AttachmentTypes = o.TryGetProperty(Key("attachment_types"), out var types) ? [.. types.EnumerateArray().Select(t => t.GetString()!)] : null,
            AgentVersion = Text(o, Key("agent_version")),
            Variant = Text(o, Key("variant")),
            CaptureContent = o.TryGetProperty(Key("capture_content"), out var capture) ? CapturePolicy(capture) : null,
            Resume = o.TryGetProperty(Key("resume"), out var resume) ? Resumed(ctx, resume) : null,
        };
        foreach (var p in o.EnumerateObject())
        {
            if (!read.Contains(p.Name)) throw new InvalidOperationException($"interaction option {p.Name} has no .NET driver");
        }
        return options;
    }

    private static LlmCall Call(JsonElement s)
    {
        DateTimeOffset? started = null, ended = null, firstToken = null;
        if (s.TryGetProperty("timing", out var timing))
        {
            ended = RudderStackAI.Clock.GetUtcNow();
            started = ended - TimeSpan.FromMilliseconds(Number(timing, "duration_ms") ?? 0);
            if (Number(timing, "first_token_ms") is { } first) firstToken = started + TimeSpan.FromMilliseconds(first);
        }
        if (Number(s, "started_ms") is { } startMs) started = DateTimeOffset.UnixEpoch.AddMilliseconds(startMs);
        if (Number(s, "ended_ms") is { } endMs) ended = DateTimeOffset.UnixEpoch.AddMilliseconds(endMs);
        return new LlmCall
        {
            Provider = Text(s, "provider"),
            Model = Text(s, "model"),
            RequestedModel = Text(s, "requested_model"),
            InputTokens = Int(s, "input_tokens") ?? 0,
            OutputTokens = Int(s, "output_tokens") ?? 0,
            ReasoningTokens = Int(s, "reasoning_tokens"),
            CachedInputTokens = Int(s, "cached_input_tokens") ?? 0,
            CacheWriteTokens = Int(s, "cache_write_tokens") ?? 0,
            CacheWrite1hTokens = Int(s, "cache_write_1h_tokens") ?? 0,
            ServiceTier = Text(s, "service_tier"),
            ServerToolCalls = s.TryGetProperty("server_tool_calls", out var server)
                ? server.EnumerateObject().ToDictionary(p => p.Name, p => p.Value.GetInt32())
                : null,
            CostUsd = Number(s, "cost_usd"),
            Credits = Number(s, "credits"),
            CallCount = (int)(Int(s, "call_count") ?? 1),
            ErrorCount = Int(s, "error_count") is { } errors ? (int)errors : null,
            AgentName = Text(s, "agent_name"),
            ResponseId = Text(s, "response_id"),
            FinishReason = Text(s, "finish_reason"),
            ErrorType = Text(s, "error_type"),
            UsageUnknown = Bool(s, "usage_known") == false,
            CallPurpose = Text(s, "call_purpose"),
            FallbackUsed = Bool(s, "fallback_used"),
            Byok = Bool(s, "byok"),
            StartedAt = started,
            EndedAt = ended,
            FirstTokenAt = firstToken,
            InputMessages = Value(s, "input_messages"),
            OutputText = Text(s, "output_text"),
            OutputToolCalls = Value(s, "output_tool_calls"),
            Integration = Text(s, "source") switch { "span" => "tracing", "wrapper" => "openai", _ => null },
            Span = Text(s, "span_id") is { } spanId
                ? new SpanSource
                {
                    TraceId = "trace",
                    SpanId = spanId,
                    ParentSpanId = Text(s, "parent_span_id"),
                    RequestModel = Text(s, "model"),
                    Start = Number(s, "started_ms") ?? 0,
                    End = Number(s, "ended_ms") ?? 0,
                    Usage = s.TryGetProperty("input_tokens", out _),
                    Output = s.TryGetProperty("output_text", out _),
                    Llm = true,
                }
                : null,
        };
    }

    private static ToolCall Tool(JsonElement c) => new()
    {
        Id = Text(c, "id"),
        Name = Text(c, "name"),
        McpServer = Text(c, "mcp_server"),
        ParentTool = Text(c, "parent_tool"),
        AgentName = Text(c, "agent_name"),
        Error = Bool(c, "error"),
        ErrorType = Text(c, "error_type"),
        DurationMs = Number(c, "duration_ms"),
        LocalId = Bool(c, "local_id") == true,
        Arguments = Value(c, "args"),
        Result = Observed(c, "result"),
    };

    // A plain error, or a retry library's wrapper whose last attempt had that HTTP status (not chained to it).
    private static FixtureException Raised(JsonElement s)
    {
        var error = new Dictionary<string, object?> { ["message"] = Text(s, "message") ?? "" };
        if (s.TryGetProperty("retry_error", out var retry))
        {
            error["name"] = "RetryError";
            error["lastError"] = new Dictionary<string, object?> { ["status"] = Int(retry, "status") };
        }
        return FixtureException.FromJson(JsonSerializer.SerializeToElement(error));
    }

    private static ToolEventRule Rule(JsonElement rule)
    {
        if (rule.ValueKind == JsonValueKind.String) return rule.GetString()!;
        var keys = rule.TryGetProperty("properties_args", out var args) ? args.EnumerateArray().Select(k => k.GetString()!).ToList() : null;
        var throws = Text(rule, "properties") == "throw";
        var when = Text(rule, "when");
        return new ToolEventRule(Text(rule, "event")!)
        {
            Properties = keys is null && !throws
                ? null
                : (args, _) => throws ? throw new InvalidOperationException("properties failed") : Pick(args, keys!),
            When = when switch
            {
                null => null,
                "never" => (_, _) => false,
                "throw" => (_, _) => throw new InvalidOperationException("when failed"),
                _ => throw new InvalidOperationException($"event rule when {when} has no .NET driver"),
            },
        };
    }

    // properties_args: the listed keys of the arguments; a missing key is left out.
    private static Dictionary<string, object?> Pick(object? args, List<string> keys)
    {
        var picked = new Dictionary<string, object?>(StringComparer.Ordinal);
        if (args is not JsonElement { ValueKind: JsonValueKind.Object } a) return picked;
        foreach (var key in keys)
        {
            if (a.TryGetProperty(key, out var value)) picked[key] = value;
        }
        return picked;
    }

    private static CreditsFunc Credits(StepContext ctx, JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.Object && value.TryGetProperty("per_input_token", out _)) return RateCredits(ctx, value);
        if (value.ValueKind == JsonValueKind.String) return _ => throw new InvalidOperationException("credits failed");
        var byModel = value.GetProperty("by_model").EnumerateObject().ToDictionary(p => p.Name, p => p.Value.GetDecimal());
        return input => input.Model is { } model && byModel.TryGetValue(model, out var credits) ? credits : null;
    }

    private static ModelPrice Price(JsonElement p) => new(
        Decimal(p, "input_per_mtok") ?? 0,
        Decimal(p, "output_per_mtok") ?? 0,
        Decimal(p, "cached_input_per_mtok"),
        Decimal(p, "cache_write_per_mtok"),
        Decimal(p, "cache_write_1h_per_mtok"),
        p.TryGetProperty("long_context", out var l)
            ? new LongContextPrice(
                l.GetProperty("threshold_tokens").GetInt64(),
                Decimal(l, "input_per_mtok") ?? 0,
                Decimal(l, "output_per_mtok") ?? 0,
                Decimal(l, "cached_input_per_mtok"),
                Decimal(l, "cache_write_per_mtok"),
                Decimal(l, "cache_write_1h_per_mtok"))
            : null,
        p.TryGetProperty("tier_multipliers", out var tiers) ? tiers.EnumerateObject().ToDictionary(t => t.Name, t => t.Value.GetDecimal()) : null,
        p.TryGetProperty("server_tool_per_call", out var fees) ? fees.EnumerateObject().ToDictionary(f => f.Name, f => f.Value.GetDecimal()) : null)
    {
        Provider = Text(p, "provider"),
    };

    private static (IReadOnlyDictionary<string, string>? Map, string? Header) Cookies(JsonElement o) =>
        !o.TryGetProperty("cookies", out var c) ? (null, null)
        : c.ValueKind == JsonValueKind.String ? (null, c.GetString())
        : (c.EnumerateObject().ToDictionary(p => p.Name, p => p.Value.GetString()!), null);

    // The interaction a pause-segments case drives (restored ones replace it), else the one the `interaction` step made current.
    private static Interaction Current(StepContext ctx) =>
        ctx.State.TryGetValue(PausedKey, out var driven) && driven is Interaction i
            ? i
            : RudderStackAI.CurrentInteraction ?? throw new InvalidOperationException("the step needs a current interaction");

    private static JsonElement Steps(JsonElement step) =>
        step.TryGetProperty("steps", out var steps) ? steps : JsonSerializer.SerializeToElement(Array.Empty<object>());

    private static Func<StepContext, JsonElement, Task> Sync(Action<StepContext, JsonElement> act) => (ctx, step) =>
    {
        act(ctx, step);
        Send(ctx);
        return Task.CompletedTask;
    };

    /// <summary>Flushes the SDK and moves what the recorder got into the case's events, for ops that make calls outside any interaction step.</summary>
    /// <param name="ctx">The running case.</param>
    /// <returns>A task that completes when the events are in the case.</returns>
    public static async Task SettleAsync(StepContext ctx)
    {
        await RudderStackAI.FlushAsync().ConfigureAwait(false);
        Send(ctx);
    }

    // Moves what the recorder got since the last step into the case's events.
    private static void Send(StepContext ctx)
    {
        var tracks = ((HookedRecorder)ctx.State[RecorderKey]!).Tracks;
        for (var i = (int)ctx.State[SentKey]!; i < tracks.Count; i++) ctx.Record(RecordedTrack.FromWire(tracks[i]));
        ctx.State[SentKey] = tracks.Count;
    }

    private static Dictionary<string, object?>? Map(JsonElement o, string key) =>
        o.ValueKind == JsonValueKind.Object && o.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.Object
            ? v.EnumerateObject().ToDictionary(p => p.Name, p => (object?)p.Value.Clone())
            : null;

    private static JsonElement? Value(JsonElement o, string key) => Observed(o, key) is { ValueKind: not JsonValueKind.Null } v ? v : null;

    // JSON null included: a tool result the SDK saw as null.
    private static JsonElement? Observed(JsonElement o, string key) =>
        o.ValueKind == JsonValueKind.Object && o.TryGetProperty(key, out var v) ? v.Clone() : null;

    private static string? Text(JsonElement o, string key) =>
        o.ValueKind == JsonValueKind.Object && o.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static bool? Bool(JsonElement o, string key) =>
        o.ValueKind == JsonValueKind.Object && o.TryGetProperty(key, out var v) && v.ValueKind is JsonValueKind.True or JsonValueKind.False
            ? v.GetBoolean()
            : null;

    private static double? Number(JsonElement o, string key) =>
        o.ValueKind == JsonValueKind.Object && o.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetDouble() : null;

    private static long? Int(JsonElement o, string key) =>
        o.ValueKind == JsonValueKind.Object && o.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.Number
            ? v.TryGetInt64(out var n) ? n : (long)v.GetDouble()
            : null;

    private static decimal? Decimal(JsonElement o, string key) =>
        o.ValueKind == JsonValueKind.Object && o.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetDecimal() : null;
}
