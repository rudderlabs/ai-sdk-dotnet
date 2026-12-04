namespace RudderStack.AI;

/// <summary>
/// Intent classification (<see cref="AIOptions.Classifier"/>): after each successful answer, <see cref="Classify"/> labels
/// the turn and the SDK sends the labels as <c>ai_interaction_classified</c>. Runs in the background, at most 16 at a
/// time with 1000 waiting; nothing waits for it, and its own model calls are never tracked. Only <c>user</c> interactions
/// are classified unless <see cref="InteractionOptions.Classify"/> says otherwise.
/// </summary>
public sealed record ClassifierOptions
{
    /// <summary>
    /// Your classifier: labels one turn. Return <see langword="null"/> (or throw) to send nothing; the failure goes to
    /// <see cref="AIOptions.OnError"/> as <see cref="ErrorKind.UserCallback"/>.
    /// </summary>
    public required Func<ClassifyTurn, CancellationToken, Task<ClassifyResult?>> Classify { get; init; }

    /// <summary>Your intents; any other intent becomes <c>other</c>. All intents are sent as given when unset.</summary>
    public IReadOnlyList<string>? Intents { get; init; }

    /// <summary>Your outcomes; any other outcome becomes <c>unclear</c>. Default: <see cref="Outcomes"/>.</summary>
    public IReadOnlyList<string>? Outcomes { get; init; }

    /// <summary>Longest a classification may take, then it is dropped. Default 5 s.</summary>
    public TimeSpan? Timeout { get; init; }
}

/// <summary>One earlier message of the conversation, as text.</summary>
/// <param name="Role">The message's role (<c>user</c>, <c>assistant</c>, ...).</param>
/// <param name="Content">Its text.</param>
public sealed record TurnMessage(string Role, string Content);

/// <summary>What a classifier sees of one interaction. Tool names only, never arguments or results.</summary>
public sealed record ClassifyTurn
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

    /// <summary>The configured intents, if any.</summary>
    public IReadOnlyList<string>? Intents { get; init; }

    /// <summary>The configured or default outcomes.</summary>
    public IReadOnlyList<string> Outcomes { get; init; } = [];
}

/// <summary>What <see cref="ClassifierOptions.Classify"/> returns.</summary>
public sealed record ClassifyResult
{
    /// <summary>One of the configured intents; anything else is sent as <c>other</c>.</summary>
    public string? Intent { get; init; }

    /// <summary>One of the outcomes; anything else is sent as <c>unclear</c>.</summary>
    public string? Outcome { get; init; }

    /// <summary>
    /// One sentence on what the user tried to do. Sent as <c>intent_summary</c> unless <c>CaptureContent.IntentSummary</c>
    /// is off: cut to one sentence of at most 25 words and 280 characters, masked, and withheld when it still matches a
    /// sensitive pattern.
    /// </summary>
    public string? IntentSummary { get; init; }

    // Set by a model-backed classifier adapter (RudderStack.AI.Extensions.AI): the event says classifier "model" and
    // carries the model that labelled the turn and what that call cost.
    internal bool ModelBacked { get; init; }

    internal string? ClassifierModel { get; init; }

    internal double? ClassifierCostUsd { get; init; }
}
