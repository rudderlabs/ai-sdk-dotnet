extern alias Rudder;

using Rudder::RudderStack;

namespace RudderStack.AI;

/// <summary>
/// Options of a background task (<see cref="RudderStackAI.RunTaskAsync{T}"/>). A task is a system interaction: it never takes a
/// user, anonymous ID, conversation or cookies from the enclosing interaction or context, and never reads cookies itself.
/// </summary>
public sealed record TaskOptions
{
    /// <summary>The actor, when the task has its own (never inherited); <c>ai_system</c> otherwise.</summary>
    public string? UserId { get; init; }

    /// <summary>The actor's anonymous ID when there is no <see cref="UserId"/> (never inherited).</summary>
    public string? AnonymousId { get; init; }

    /// <summary>Thread or chat ID; from the interaction the task chains to, else a new UUID (the interaction ID with <see cref="OneShot"/>).</summary>
    public string? ConversationId { get; init; }

    /// <summary>With no <see cref="ConversationId"/>, use the interaction ID as the conversation ID.</summary>
    public bool OneShot { get; init; }

    /// <summary>Your own interaction ID, sent unchanged; a new UUID when unset.</summary>
    public string? InteractionId { get; init; }

    /// <summary>The AI feature, for example <c>support_bot</c>.</summary>
    public string? Feature { get; init; }

    /// <summary>Where the work runs (<c>web</c>, <c>mobile</c>, <c>slack</c>, ...); an invalid value is dropped with a warning.</summary>
    public string? Surface { get; init; }

    /// <summary>What the task is for, when known up front.</summary>
    public string? Intent { get; init; }

    /// <summary>Sent as <c>trace_id</c>.</summary>
    public string? TraceId { get; init; }

    /// <summary>Customer, workspace or tenant (<c>account_id</c>).</summary>
    public string? AccountId { get; init; }

    /// <summary>The human the work is for (<c>on_behalf_of</c>), not the actor.</summary>
    public string? OnBehalfOf { get; init; }

    /// <summary>Why the task started (<c>trigger_source</c>); <c>agent</c> when it chains to a parent.</summary>
    public string? TriggerSource { get; init; }

    /// <summary>The update that started the task (<c>trigger_event_id</c>).</summary>
    public string? TriggerEventId { get; init; }

    /// <summary>The interaction that started the task; the current interaction when unset and not <see cref="Detached"/>.</summary>
    public string? ParentInteractionId { get; init; }

    /// <summary>Do not chain to the current interaction: no parent, no inherited conversation, no <c>trigger_source</c> default. Wins over an explicit <see cref="ParentInteractionId"/>: the task then has no parent.</summary>
    public bool Detached { get; init; }

    /// <summary>The agent or feature release that answers (<c>agent_version</c>).</summary>
    public string? AgentVersion { get; init; }

    /// <summary>Experiment arm or rollout variant (<c>variant</c>).</summary>
    public string? Variant { get; init; }

    /// <summary>RudderStack client for this task's events.</summary>
    public IRudderAnalyticsClient? Analytics { get; init; }

    /// <summary>Overrides <see cref="AIOptions.CaptureContent"/> for this task.</summary>
    public CaptureContentPolicy? CaptureContent { get; init; }

    /// <summary>Overrides <see cref="AIOptions.ToolBreakdown"/> for this task, both ways.</summary>
    public bool? ToolBreakdown { get; init; }

    /// <summary>Classify this task when a classifier is configured; off by default for a system task.</summary>
    public bool? Classify { get; init; }

    /// <summary>Extra message context merged into every event; from the context when unset.</summary>
    public IReadOnlyDictionary<string, object?>? Context { get; init; }

    /// <summary>Continues a paused task from its snapshot (<see cref="Interaction.Pause"/>); no <c>ai_task_started</c> is sent.</summary>
    public PausedInteraction? Resume { get; init; }

    /// <summary>
    /// Flush the RudderStack clients when the task ends, for workers and Lambdas that exit right after. Default on, except for
    /// a task that chains to the interaction it runs in (a sub-agent), which must not wait on the network.
    /// </summary>
    public bool? Flush { get; init; }

    /// <summary>The longest the end-of-task classification and flush wait together; 2 s when unset.</summary>
    public TimeSpan? FlushTimeout { get; init; }
}
