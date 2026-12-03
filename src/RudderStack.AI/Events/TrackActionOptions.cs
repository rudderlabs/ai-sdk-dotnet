extern alias Rudder;

using Rudder::RudderStack;

namespace RudderStack.AI;

/// <summary>What <see cref="RudderStackAI.TrackAction"/> sends: <c>ai_user_action</c> for something a user did with an answer.</summary>
public sealed record TrackActionOptions
{
    /// <summary>One of <see cref="ActionTypes"/>; another value is sent with a warning. Required.</summary>
    public string? ActionType { get; init; }

    /// <summary>The <c>interaction_id</c> of the answer the user acted on. Required.</summary>
    public string? InteractionId { get; init; }

    /// <summary>The answer's <c>conversation_id</c>; from the enclosing context when unset. Required.</summary>
    public string? ConversationId { get; init; }

    /// <summary>
    /// Details such as <c>feedback_type</c> and <c>feedback_value</c>, or <c>card_kind</c> and <c>target_type</c> for
    /// <see cref="ActionTypes.ClickedThrough"/>. <c>feedback_text</c> is free text: sent only with
    /// <c>CaptureContent.FeedbackText</c> on, and masked.
    /// </summary>
    public IReadOnlyDictionary<string, object?>? ActionDetails { get; init; }

    /// <summary>The user (<c>userId</c>); from the context, then the cookies of the enclosing context.</summary>
    public string? UserId { get; init; }

    /// <summary>The visitor's anonymous ID; from the context, then the cookies.</summary>
    public string? AnonymousId { get; init; }

    /// <summary>Customer, workspace or tenant (<c>account_id</c>); from the context when unset.</summary>
    public string? AccountId { get; init; }

    /// <summary>The human who owns the work acted on (<c>on_behalf_of</c>); from the context when unset.</summary>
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
