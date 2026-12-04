using System.Text.Json.Nodes;

namespace RudderStack.AI;

/// <summary>An app-started span (<see cref="RudderStackAI.StartSpan"/>): current on the starting flow until it ends.</summary>
internal sealed class ManualSpan : ISpan
{
    private readonly SdkSpan span;
    private readonly string name;
    private readonly bool toolSpan;
    private readonly SdkSpan? previous;
    private readonly Dictionary<string, object?> attributes = new(StringComparer.Ordinal);
    private readonly object gate = new();

    internal ManualSpan(SdkSpan span, SpanOptions options)
    {
        this.span = span;
        name = options.Name;
        toolSpan = options.Operation == SpanOperation.ExecuteTool;
        previous = Ambient.Span.Value;
        attributes["gen_ai.operation.name"] = Operation(options.Operation);
        attributes["rudderstack.span_source"] = "manual";
        Merge(options.Attributes);
        Ambient.Span.Value = span;
    }

    public string TraceId => span.TraceId;

    public string SpanId => span.SpanId;

    public void SetAttributes(IReadOnlyDictionary<string, object?> values)
    {
        if (span.Ended) return;
        try
        {
            Merge(values);
        }
        catch (Exception ex)
        {
            ErrorReporter.Report(ErrorKind.Internal, "span.attributes", ex);
        }
    }

    public void End(Exception? error = null)
    {
        if (!span.TryEnd()) return;
        var endedAt = RudderStackAI.Clock.GetUtcNow();
        if (ReferenceEquals(Ambient.Span.Value, span)) Ambient.Span.Value = previous;
        try
        {
            var captured = new Dictionary<string, JsonNode?>(StringComparer.Ordinal);
            var report = new CaptureReport();
            Dictionary<string, object?> snapshot;
            lock (gate) snapshot = new(attributes, StringComparer.Ordinal);
            foreach (var (key, value) in snapshot)
            {
                if (!SpanContentKeys.Keeps(key, span.Kinds, toolSpan, RudderStackAI.LibraryName)) continue;
                if (ValueCapture.TryCapture(value, new CaptureBudget(), out var node, report)) captured[key] = node;
            }
            var failed = error is not null;
            var draft = new SpanDraft(
                name,
                captured,
                endedAt,
                failed,
                failed ? error!.GetType().Name : null,
                failed && span.Kinds.Messages ? SpanEmitter.SafeMessage(error!) : null,
                ContentMasked: false,
                ToolSpan: toolSpan);
            SpanEmitter.Send(span, draft);
        }
        catch (Exception ex)
        {
            ErrorReporter.Report(ErrorKind.Internal, "span.end", ex);
        }
    }

    public void Dispose() => End();

    private void Merge(IReadOnlyDictionary<string, object?>? values)
    {
        if (values is null) return;
        // The app's enumerator runs outside the lock: it may touch this span from another thread.
        var copy = values.ToList();
        lock (gate)
        {
            foreach (var (key, value) in copy)
            {
                if (key is "gen_ai.operation.name" or "rudderstack.span_source") continue;
                attributes[key] = value;
            }
        }
    }

    private static string Operation(SpanOperation operation) => operation switch
    {
        SpanOperation.ExecuteTool => "execute_tool",
        SpanOperation.Retrieval => "retrieval",
        _ => "invoke_agent",
    };
}
