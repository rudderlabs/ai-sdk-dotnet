namespace RudderStack.AI;

/// <summary>What a manual span does; the value of its <c>gen_ai.operation.name</c> attribute.</summary>
public enum SpanOperation
{
    /// <summary>A tool execution (<c>execute_tool</c>); its content is the tool's arguments and result.</summary>
    ExecuteTool,

    /// <summary>A retrieval (<c>retrieval</c>).</summary>
    Retrieval,

    /// <summary>An agent invocation (<c>invoke_agent</c>).</summary>
    InvokeAgent,
}

/// <summary>Describes a manual span for <see cref="RudderStackAI.StartSpan"/>.</summary>
public sealed record SpanOptions
{
    /// <summary>The span name.</summary>
    public required string Name { get; init; }

    /// <summary>What the span does.</summary>
    public required SpanOperation Operation { get; init; }

    /// <summary>
    /// Attributes to start with. Their values are read when the span ends, and kept per the span content policy
    /// (<c>CaptureContent.Spans</c>): content attributes only with their kind on, always masked.
    /// </summary>
    public IReadOnlyDictionary<string, object?>? Attributes { get; init; }
}

/// <summary>A manual span. It sends one <c>ai_otel_span</c> event when it ends; ending twice is a no-op.</summary>
public interface ISpan : IDisposable
{
    /// <summary>The W3C trace ID (32 hex digits); empty when <see cref="AIOptions.EmitSpans"/> is off.</summary>
    string TraceId { get; }

    /// <summary>The W3C span ID (16 hex digits); empty when <see cref="AIOptions.EmitSpans"/> is off.</summary>
    string SpanId { get; }

    /// <summary>Adds or replaces attributes until the span ends; a later value wins.</summary>
    /// <param name="attributes">The attributes.</param>
    void SetAttributes(IReadOnlyDictionary<string, object?> attributes);

    /// <summary>Ends the span. <paramref name="error"/> marks it failed; its message is kept only with span message capture on.</summary>
    /// <param name="error">The failure, if any; never changed or wrapped.</param>
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Naming", "CA1716:Identifiers should not match keywords", Justification = "End and error are the span API's own words")]
    void End(Exception? error = null);
}
