extern alias Rudder;

using Rudder::RudderStack;

namespace RudderStack.AI;

/// <summary>
/// What <see cref="RudderStackAI.TrackLimitReached"/> sends: <c>ai_limit_reached</c> when a user or account hits a usage
/// limit of your AI feature (credits, messages, a rate limit you enforce). Provider rate limits are not this event: they
/// are <c>error_type: rate_limit</c> on the answer.
/// </summary>
public sealed record TrackLimitReachedOptions
{
    /// <summary>Which limit was hit, as you name it (<c>limit_type</c>): <c>credits</c>, <c>messages</c>, <c>tokens</c>... Required.</summary>
    public string? LimitType { get; init; }

    /// <summary>The AI feature the limit applies to (<c>feature</c>); from the context when unset.</summary>
    public string? Feature { get; init; }

    /// <summary>The interaction the limit stopped, if any (<c>interaction_id</c>).</summary>
    public string? InteractionId { get; init; }

    /// <summary>Its conversation (<c>conversation_id</c>); from the context when unset.</summary>
    public string? ConversationId { get; init; }

    /// <summary>The user (<c>userId</c>); from the context, then the cookies of the enclosing context.</summary>
    public string? UserId { get; init; }

    /// <summary>The visitor's anonymous ID; from the context, then the cookies.</summary>
    public string? AnonymousId { get; init; }

    /// <summary>Customer, workspace or tenant (<c>account_id</c>); from the context when unset.</summary>
    public string? AccountId { get; init; }

    /// <summary>The human the work was for (<c>on_behalf_of</c>); from the context when unset.</summary>
    public string? OnBehalfOf { get; init; }

    /// <summary>Where the user met the AI (<see cref="Surfaces"/>); from the context when unset.</summary>
    public string? Surface { get; init; }

    /// <summary>Version of the agent or AI feature (<c>agent_version</c>); from the context when unset.</summary>
    public string? AgentVersion { get; init; }

    /// <summary>Experiment arm or rollout variant (<c>variant</c>); from the context when unset.</summary>
    public string? Variant { get; init; }

    /// <summary>RudderStack client for this event; from the context, then <see cref="AIOptions.Analytics"/>.</summary>
    public IRudderAnalyticsClient? Analytics { get; init; }

    /// <summary>Extra message context for this event; from the context when unset.</summary>
    public IReadOnlyDictionary<string, object?>? Context { get; init; }
}
