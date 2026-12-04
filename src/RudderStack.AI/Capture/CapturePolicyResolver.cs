namespace RudderStack.AI;

/// <summary>Resolves <see cref="AIOptions.CaptureContent"/> levels into the capture in force.</summary>
internal static class CapturePolicyResolver
{
    /// <summary>
    /// Levels most general first (global, then interaction, task, MCP or exporter); null means the level sets nothing.
    /// Per kind: the level's key, else its <c>Default</c>, else the level above; nothing set means off.
    /// <c>IntentSummary</c> and <c>Spans.Http</c> count only where set.
    /// </summary>
    internal static ResolvedCapture Resolve(params ReadOnlySpan<CaptureContentPolicy?> levels)
    {
        var spans = new SpanCapture(
            Walk(levels, l => l.Spans is { } s ? s.Messages ?? s.Default ?? l.Default : l.Default) ?? false,
            Walk(levels, l => l.Spans is { } s ? s.ToolCalls ?? s.Default ?? l.Default : l.Default) ?? false,
            Walk(levels, l => l.Spans?.Http) ?? false);
        return new ResolvedCapture(
            Walk(levels, l => l.AnswerText ?? l.Default) ?? false,
            Walk(levels, l => l.LlmCalls ?? l.Default) ?? false,
            Walk(levels, l => l.FeedbackText ?? l.Default) ?? false,
            Walk(levels, l => l.ScoreExplanation ?? l.Default) ?? false,
            Walk(levels, l => l.CallReason ?? l.Default) ?? false,
            Walk(levels, l => l.ErrorMessage ?? l.Default) ?? false,
            Walk(levels, l => l.IntentSummary),
            Walk(levels, l => l.Default) ?? false,
            spans);
    }

    // First value set, from the most specific level up.
    private static bool? Walk(ReadOnlySpan<CaptureContentPolicy?> levels, Func<CaptureContentPolicy, bool?> pick)
    {
        for (var i = levels.Length - 1; i >= 0; i--)
        {
            if (levels[i] is { } level && pick(level) is { } value) return value;
        }
        return null;
    }
}
