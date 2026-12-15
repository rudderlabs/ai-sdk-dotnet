extern alias Rudder;

using Rudder::RudderStack;

namespace RudderStack.AI;

/// <summary>
/// What <see cref="RudderStackAI.TrackClassification"/> sends: <c>ai_interaction_classified</c> from your own pipeline, for
/// any interaction (ended, errored or cancelled too). No open interaction or classifier is needed.
/// </summary>
public sealed record TrackClassificationOptions
{
    /// <summary>The <c>interaction_id</c> of the answer classified. Required.</summary>
    public string? InteractionId { get; init; }

    /// <summary>The answer's <c>conversation_id</c>; from the enclosing context when unset. Required.</summary>
    public string? ConversationId { get; init; }

    /// <summary>Non-empty intent. Sent as given unless <see cref="AIOptions.Classifier"/> lists intents: then others become <c>other</c>. Required.</summary>
    public string? Intent { get; init; }

    /// <summary>The outcome; one not in the configured or default outcomes becomes <c>unclear</c>. Required.</summary>
    public string? Outcome { get; init; }

    /// <summary>One sentence: masked, at most 280 characters, withheld when sensitive patterns remain or <c>CaptureContent.IntentSummary</c> is off.</summary>
    public string? IntentSummary { get; init; }

    /// <summary>Who classified the turn: <c>model</c> (default) or <c>custom</c>.</summary>
    public string? Classifier { get; init; }

    /// <summary>The classifier's model, when known.</summary>
    public string? ClassifierModel { get; init; }

    /// <summary>Classifier duration in milliseconds, non-negative; rounded.</summary>
    public double? ClassifierDurationMs { get; init; }

    /// <summary>Classifier cost in USD, finite and non-negative. Marked as reported and never added to the interaction's cost.</summary>
    public double? ClassifierCostUsd { get; init; }

    /// <summary>The user (<c>userId</c>); from the context, then the cookies of the enclosing context.</summary>
    public string? UserId { get; init; }

    /// <summary>The visitor's anonymous ID; from the context, then the cookies.</summary>
    public string? AnonymousId { get; init; }

    /// <summary>The answer's AI feature (<c>feature</c>); from the context when unset.</summary>
    public string? Feature { get; init; }

    /// <summary>Where the user met the AI (<see cref="Surfaces"/>); from the context when unset.</summary>
    public string? Surface { get; init; }

    /// <summary><c>user</c> or <c>system</c>: who started the classified answer.</summary>
    public string? Trigger { get; init; }

    /// <summary>Customer, workspace or tenant (<c>account_id</c>); from the context when unset.</summary>
    public string? AccountId { get; init; }

    /// <summary>The human who owns the work (<c>on_behalf_of</c>); from the context when unset.</summary>
    public string? OnBehalfOf { get; init; }

    /// <summary>Version of the agent or AI feature (<c>agent_version</c>); from the context when unset.</summary>
    public string? AgentVersion { get; init; }

    /// <summary>Experiment arm or rollout variant (<c>variant</c>); from the context when unset.</summary>
    public string? Variant { get; init; }

    /// <summary>RudderStack client for this event; from the context, then <see cref="AIOptions.Analytics"/>.</summary>
    public IRudderAnalyticsClient? Analytics { get; init; }

    /// <summary>Extra message context for this event; from the context when unset.</summary>
    public IReadOnlyDictionary<string, object?>? Context { get; init; }
}
