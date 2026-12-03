using System.Text.Json;

namespace RudderStack.AI.TestKit;

public static partial class CoreOps
{
    private const string ClockKey = "core.clock";
    private const string ChatInput = "hello";
    private const string ChatOutput = "answer";

    // The emit-spans fixture's steps: a manual span with nested steps, and a provider chat call.
    private static void RegisterSpans(OpRegistry ops)
    {
        ops.Register("span", ["name", "operation", "advance_ms", "attributes", "error", "steps"], SpanStep);
        ops.Register("chat", ["provider", "model", "advance_ms", "attempt_durations_ms", "afc_turns", "error"], ChatStep);
    }

    private static void UseClock(StepContext ctx, JsonElement clock)
    {
        var test = new TestClock(DateTimeOffset.FromUnixTimeMilliseconds(clock.GetProperty("start_ms").GetInt64()));
        ctx.State[ClockKey] = test;
        RudderStackAI.Clock = test;
    }

    // Fixed IDs in request order: trace IDs for new traces only, span IDs for each span.
    private static void UseIds(JsonElement ids)
    {
        var traces = new Queue<string>(ids.GetProperty("trace_ids").EnumerateArray().Select(i => i.GetString()!));
        var spans = new Queue<string>(ids.GetProperty("span_ids").EnumerateArray().Select(i => i.GetString()!));
        SpanEmitter.IdSource = bytes => (bytes == 16 ? traces : spans).Dequeue();
    }

    private static async Task SpanStep(StepContext ctx, JsonElement step)
    {
        var span = RudderStackAI.StartSpan(new SpanOptions
        {
            Name = Text(step, "name")!,
            Operation = Text(step, "operation") switch
            {
                "execute_tool" => SpanOperation.ExecuteTool,
                "retrieval" => SpanOperation.Retrieval,
                "invoke_agent" => SpanOperation.InvokeAgent,
                var other => throw new InvalidOperationException($"span operation {other} has no .NET driver"),
            },
            Attributes = step.TryGetProperty("attributes", out var attributes)
                ? attributes.EnumerateObject().ToDictionary(a => a.Name, a => Materialize(a.Value))
                : null,
        });
        try
        {
            await ctx.RunStepsAsync(Steps(step)).ConfigureAwait(false);
            Advance(ctx, (long)(Number(step, "advance_ms") ?? 0));
            if (Text(step, "error") is { } message) throw new InvalidOperationException(message);
        }
        catch (Exception ex)
        {
            span.End(ex);
            throw;
        }
        span.End();
    }

    // One provider request: the wrapper span is current while the request runs, then the call is recorded on its span.
    private static Task ChatStep(StepContext ctx, JsonElement step)
    {
        var interaction = Current(ctx);
        var startedAt = RudderStackAI.Clock.GetUtcNow();
        var span = SpanEmitter.BeginWrapper(interaction, startedAt);
        using (SpanEmitter.Enter(span))
        {
            var attempts = step.TryGetProperty("attempt_durations_ms", out var list) ? list.EnumerateArray().Sum(a => a.GetInt64()) : (long)(Number(step, "advance_ms") ?? 0);
            Advance(ctx, attempts);
        }
        var failure = Text(step, "error") is { } message ? new InvalidOperationException(message) : null;
        var call = new LlmCall
        {
            Provider = Text(step, "provider"),
            Model = "m",
            RequestedModel = "m",
            InputTokens = 2,
            OutputTokens = 1,
            InputMessages = new[] { new { role = "user", content = ChatInput } },
            OutputText = ChatOutput,
            StartedAt = startedAt,
            EndedAt = RudderStackAI.Clock.GetUtcNow(),
            ErrorType = failure is null ? null : "api_error",
            SpanId = span?.SpanId,
        };
        interaction.RecordCall(call);
        SpanEmitter.FinishWrapper(span, interaction, call, failure);
        Send(ctx);
        return failure is null ? Task.CompletedTask : throw failure;
    }

    private static void Advance(StepContext ctx, long ms) => ((TestClock)ctx.State[ClockKey]!).Advance(TimeSpan.FromMilliseconds(ms));

    // Portable container descriptors (FIXTURE-FORMAT.md, emit-spans) become the runtime values a driver would hold.
    private static object? Materialize(JsonElement value)
    {
        switch (value.ValueKind)
        {
            case JsonValueKind.String: return value.GetString();
            case JsonValueKind.Number: return value.TryGetInt64(out var n) ? n : value.GetDouble();
            case JsonValueKind.True or JsonValueKind.False: return value.GetBoolean();
            case JsonValueKind.Array: return value.EnumerateArray().Select(Materialize).ToList();
            case JsonValueKind.Object: break;
            default: return null;
        }
        if (!value.TryGetProperty("$container", out var kind)) return value.EnumerateObject().ToDictionary(p => p.Name, p => Materialize(p.Value));
        switch (kind.GetString())
        {
            case "bytes":
                return value.GetProperty("values").EnumerateArray().Select(b => (byte)b.GetInt32()).ToArray();
            case "bigint":
                return System.Numerics.BigInteger.Parse(value.GetProperty("value").GetString()!, System.Globalization.CultureInfo.InvariantCulture);
            case "symbol":
                return new Symbol();
            case "set":
                return new HashSet<object?>(value.GetProperty("values").EnumerateArray().Select(Materialize));
            case "map":
                var map = new System.Collections.Hashtable();
                foreach (var e in value.GetProperty("entries").EnumerateArray()) map[Materialize(e[0])!] = Materialize(e[1]);
                return map;
            case "class":
                return new Dictionary<string, object?>(value.GetProperty("fields").EnumerateObject().ToDictionary(f => f.Name, f => Materialize(f.Value)));
            case "cycle":
                var cycle = (Dictionary<string, object?>)Materialize(value.GetProperty("value"))!;
                cycle[value.GetProperty("self_key").GetString()!] = cycle;
                return cycle;
            default:
                throw new InvalidOperationException($"container {kind.GetString()} has no .NET driver");
        }
    }

    private sealed class Symbol;

    private sealed class TestClock(DateTimeOffset start) : TimeProvider
    {
        private long ticks = start.UtcTicks;

        public override DateTimeOffset GetUtcNow() => new(Interlocked.Read(ref ticks), TimeSpan.Zero);

        public void Advance(TimeSpan by) => Interlocked.Add(ref ticks, by.Ticks);
    }
}
