using System.Collections.Concurrent;
using System.Text.Json;

namespace RudderStack.AI.TestKit;

/// <summary>One running fixture case, as its op handlers see it.</summary>
public sealed class StepContext
{
    private readonly OpRegistry ops;
    private readonly List<RecordedTrack> events = [];

    internal StepContext(string fixture, FixtureCase @case, MockLlmHandler llm, OpRegistry ops)
    {
        Fixture = fixture;
        Case = @case;
        Llm = llm;
        this.ops = ops;
    }

    /// <summary>The fixture file name.</summary>
    public string Fixture { get; }

    /// <summary>The running case.</summary>
    public FixtureCase Case { get; }

    /// <summary>The case's mock LLM, with the case's <c>replies</c> queued.</summary>
    public MockLlmHandler Llm { get; }

    /// <summary>Per-case state shared by the handlers (current interaction, saved snapshots, ...).</summary>
    public IDictionary<string, object?> State { get; } = new ConcurrentDictionary<string, object?>(StringComparer.Ordinal);

    internal ConcurrentDictionary<string, Interaction> Interactions { get; } = new(StringComparer.Ordinal);

    /// <summary>The track calls the case produced so far, in order.</summary>
    public IReadOnlyList<RecordedTrack> Events
    {
        get
        {
            lock (events) return [.. events];
        }
    }

    /// <summary>Appends a track call; the case's recording client calls it, from any thread.</summary>
    public void Record(RecordedTrack track)
    {
        ArgumentNullException.ThrowIfNull(track);
        lock (events) events.Add(track);
    }

    /// <summary>A step's op: its <c>op</c>, else its <c>kind</c> (the span fixtures name steps by kind); empty when it has neither.</summary>
    internal static string StepName(JsonElement step) =>
        (step.TryGetProperty("op", out var op) ? op : step.TryGetProperty("kind", out var kind) ? kind : default) is { ValueKind: JsonValueKind.String } name
            ? name.GetString()!
            : "";

    /// <summary>Runs a JSON array of steps in order through the registered handlers.</summary>
    public async Task RunStepsAsync(JsonElement steps)
    {
        foreach (var step in steps.EnumerateArray())
        {
            var op = StepName(step);
            var handler = ops.HandlerOf(op)
                ?? throw new InvalidOperationException($"op {op} has no .NET handler (check Applicability before running)");
            await handler(this, step).ConfigureAwait(false);
        }
    }
}
