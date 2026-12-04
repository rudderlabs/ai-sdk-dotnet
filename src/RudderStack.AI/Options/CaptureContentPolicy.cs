namespace RudderStack.AI;

/// <summary>
/// Which kinds of agent and user text to send. Per kind, its own key wins, then <see cref="Default"/>, then the level
/// above (global, then interaction, task or integration); nothing set means off. Masking and length caps always apply.
/// </summary>
public sealed record CaptureContentPolicy
{
    /// <summary>Every kind (except <see cref="IntentSummary"/> and <see cref="SpanCapturePolicy.Http"/>): <c>Default = true</c>.</summary>
    public static CaptureContentPolicy All { get; } = new() { Default = true };

    /// <summary>No kind (except <see cref="IntentSummary"/>, which only its own key gates): <c>Default = false</c>.</summary>
    public static CaptureContentPolicy None { get; } = new() { Default = false };

    /// <summary>Kinds not set at this level.</summary>
    public bool? Default { get; init; }

    /// <summary><c>prompt_text</c> and <c>response_text</c>.</summary>
    public bool? AnswerText { get; init; }

    /// <summary>Per-call <c>input_messages</c>, <c>output_text</c> and <c>output_tool_calls</c> on <c>ai_llm_response_received</c>.</summary>
    public bool? LlmCalls { get; init; }

    /// <summary><c>feedback_text</c> and <c>capability_detail</c>.</summary>
    public bool? FeedbackText { get; init; }

    /// <summary>Score <c>explanation</c>.</summary>
    public bool? ScoreExplanation { get; init; }

    /// <summary>MCP <c>call_reason</c>.</summary>
    public bool? CallReason { get; init; }

    /// <summary>MCP <c>error_message</c>.</summary>
    public bool? ErrorMessage { get; init; }

    /// <summary>
    /// <c>intent_summary</c>. Only this key gates it (<see cref="Default"/> does not): unset keeps it sent whenever the
    /// classifier or <c>TrackClassification</c> provides one.
    /// </summary>
    public bool? IntentSummary { get; init; }

    /// <summary>Span content; unset kinds fall back to <see cref="Default"/>.</summary>
    public SpanCapturePolicy? Spans { get; init; }

    /// <summary><see langword="true"/> is <see cref="All"/>, <see langword="false"/> is <see cref="None"/>.</summary>
    public static implicit operator CaptureContentPolicy(bool capture) => FromBoolean(capture);

    /// <summary><see langword="true"/> is <see cref="All"/>, <see langword="false"/> is <see cref="None"/>.</summary>
    public static CaptureContentPolicy FromBoolean(bool capture) => capture ? All : None;
}
