namespace RudderStack.AI;

/// <summary>Span content kinds kept, as resolved.</summary>
internal sealed record SpanCapture(bool Messages, bool ToolCalls, bool Http);

/// <summary>
/// The content capture in force for one interaction, task, MCP request or exported span. <c>IntentSummary</c> null: not
/// set at any level, so <c>intent_summary</c> is sent as before the policy. <c>Fallback</c>: the <c>Default</c> chain
/// alone, for custom properties named <c>intent_summary</c>.
/// </summary>
internal sealed record ResolvedCapture(
    bool AnswerText,
    bool LlmCalls,
    bool FeedbackText,
    bool ScoreExplanation,
    bool CallReason,
    bool ErrorMessage,
    bool? IntentSummary,
    bool Fallback,
    SpanCapture Spans)
{
    /// <summary>Any kind on: the old boolean meaning.</summary>
    internal bool Any =>
        AnswerText || LlmCalls || FeedbackText || ScoreExplanation || CallReason || ErrorMessage ||
        IntentSummary == true || Spans.Messages || Spans.ToolCalls || Spans.Http;

    /// <summary>Whether the content property <paramref name="field"/> (snake_case) is captured.</summary>
    internal bool CapturesField(string field) => field switch
    {
        "prompt_text" or "response_text" => AnswerText,
        "feedback_text" or "capability_detail" => FeedbackText,
        "explanation" => ScoreExplanation,
        "intent_summary" => IntentSummary ?? Fallback,
        "call_reason" => CallReason,
        "error_message" => ErrorMessage,
        "input_messages" or "output_text" or "output_tool_calls" => LlmCalls,
        _ => Any,
    };
}
