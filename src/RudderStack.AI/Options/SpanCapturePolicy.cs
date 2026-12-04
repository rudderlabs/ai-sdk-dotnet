namespace RudderStack.AI;

/// <summary>Which kinds of span content SDK and exported spans keep (masked).</summary>
public sealed record SpanCapturePolicy
{
    /// <summary>Kinds not set here: message and tool-call content. Not URLs: <see cref="Http"/> must be set itself.</summary>
    public bool? Default { get; init; }

    /// <summary>Prompt and completion text, system instructions, retrieval, error text and message or choice events.</summary>
    public bool? Messages { get; init; }

    /// <summary><c>gen_ai.tool.call.arguments</c> and <c>gen_ai.tool.call.result</c>.</summary>
    public bool? ToolCalls { get; init; }

    /// <summary><c>url.path</c>, and <c>url.full</c>, <c>http.url</c> or <c>http.target</c> without the query string. Off unless set.</summary>
    public bool? Http { get; init; }

    /// <summary>Sets <see cref="Default"/>: every kind except <see cref="Http"/>.</summary>
    public static implicit operator SpanCapturePolicy(bool capture) => FromBoolean(capture);

    /// <summary>Sets <see cref="Default"/>: every kind except <see cref="Http"/>.</summary>
    public static SpanCapturePolicy FromBoolean(bool capture) => new() { Default = capture };
}
