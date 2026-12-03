namespace RudderStack.AI;

/// <summary>
/// Production evaluation (<see cref="AIOptions.Evaluator"/>): after each successful answer, <see cref="Evaluate"/> scores
/// it and the SDK sends each valid score as <c>ai_interaction_scored</c>. Runs in the background beside the classifier
/// (same limits), with a 5 s timeout; nothing waits for it, and its own model calls are never tracked.
/// </summary>
public sealed record EvaluatorOptions
{
    /// <summary>
    /// Your evaluator: returns one score per criterion, or none. A throw is reported as
    /// <see cref="ErrorKind.UserCallback"/> and sends nothing; an invalid score is dropped with a warning.
    /// </summary>
    public required Func<EvaluationTurn, CancellationToken, Task<IReadOnlyList<Score>?>> Evaluate { get; init; }
}

/// <summary>What an evaluator sees of one successful interaction. Tool names only, never arguments or results.</summary>
public sealed record EvaluationTurn
{
    /// <summary>The interaction's ID.</summary>
    public required string InteractionId { get; init; }

    /// <summary>The conversation's ID.</summary>
    public required string ConversationId { get; init; }

    /// <summary>The prompt, cut to a third of 12,000 characters.</summary>
    public string? Prompt { get; init; }

    /// <summary>The answer, cut to a third of 12,000 characters.</summary>
    public string? Answer { get; init; }

    /// <summary>The distinct names of the tools called.</summary>
    public IReadOnlyList<string> ToolNames { get; init; } = [];

    /// <summary>Earlier messages, oldest first, within the 12,000-character cap for the whole turn.</summary>
    public IReadOnlyList<TurnMessage> History { get; init; } = [];
}

/// <summary>One score of an interaction: at least one of <see cref="ScoreValue"/> and <see cref="ScoreLabel"/>.</summary>
public record Score
{
    /// <summary>What was scored, for example <c>groundedness</c> (<c>evaluation_name</c>). Required.</summary>
    public string? EvaluationName { get; init; }

    /// <summary>The numeric score (<c>score_value</c>); a non-finite number is left out.</summary>
    public double? ScoreValue { get; init; }

    /// <summary>The label, for example <c>pass</c> (<c>score_label</c>).</summary>
    public string? ScoreLabel { get; init; }

    /// <summary><c>model</c> (an LLM judge), <c>code</c> (a deterministic check) or <c>human</c>. Required.</summary>
    public string? Evaluator { get; init; }

    /// <summary><see langword="true"/> when the interaction was picked by sampling rather than scored every time.</summary>
    public bool? Sampled { get; init; }

    /// <summary>
    /// Why the score was given. Sent only with <c>CaptureContent.ScoreExplanation</c> on, masked and capped at 280
    /// characters. Treat as personal data.
    /// </summary>
    public string? Explanation { get; init; }
}
