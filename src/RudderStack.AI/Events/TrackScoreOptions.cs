extern alias Rudder;

using Rudder::RudderStack;

namespace RudderStack.AI;

/// <summary>What <see cref="RudderStackAI.TrackScore"/> sends: <c>ai_interaction_scored</c> for a score from elsewhere (a human review, an offline judge).</summary>
public sealed record TrackScoreOptions : Score
{
    /// <summary>The <c>interaction_id</c> of the answer scored. Required.</summary>
    public string? InteractionId { get; init; }

    /// <summary>The answer's <c>conversation_id</c>; from the enclosing context when unset. Required.</summary>
    public string? ConversationId { get; init; }

    /// <summary>The user (<c>userId</c>); from the context, then the cookies of the enclosing context.</summary>
    public string? UserId { get; init; }

    /// <summary>The visitor's anonymous ID; from the context, then the cookies.</summary>
    public string? AnonymousId { get; init; }

    /// <summary>The answer's AI feature (<c>feature</c>); from the context when unset.</summary>
    public string? Feature { get; init; }

    /// <summary>Where the user met the AI (<see cref="Surfaces"/>); from the context when unset.</summary>
    public string? Surface { get; init; }

    /// <summary><c>user</c> or <c>system</c>: who started the scored answer.</summary>
    public string? Trigger { get; init; }

    /// <summary>Customer, workspace or tenant (<c>account_id</c>); from the context when unset.</summary>
    public string? AccountId { get; init; }

    /// <summary>The human who owns the work scored (<c>on_behalf_of</c>); from the context when unset.</summary>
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
