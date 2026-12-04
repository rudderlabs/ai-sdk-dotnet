extern alias Rudder;

using Rudder::RudderStack;

namespace RudderStack.AI;

/// <summary>
/// Options of one interaction (<see cref="RudderStackAI.StartInteraction"/>, <see cref="RudderStackAI.RunInteractionAsync{T}"/>).
/// Every option is optional; unset identity and background fields come from <see cref="RudderStackAI.UseContext"/>.
/// </summary>
public sealed record InteractionOptions
{
    /// <summary>Your user ID; from the context, then the RudderStack cookies.</summary>
    public string? UserId { get; init; }

    /// <summary>Anonymous ID when there is no user ID; from the context, then the cookies.</summary>
    public string? AnonymousId { get; init; }

    /// <summary>Thread or chat ID; from the context, else a new UUID (the interaction ID with <see cref="OneShot"/>).</summary>
    public string? ConversationId { get; init; }

    /// <summary>With no explicit or context <see cref="ConversationId"/>, use the interaction ID as the conversation ID.</summary>
    public bool OneShot { get; init; }

    /// <summary>Your own interaction ID, sent unchanged; a new UUID when unset.</summary>
    public string? InteractionId { get; init; }

    /// <summary>The AI feature, for example <c>support_bot</c>.</summary>
    public string? Feature { get; init; }

    /// <summary>Where the user met the AI (<c>web</c>, <c>mobile</c>, <c>slack</c>, ...); an invalid value is dropped with a warning.</summary>
    public string? Surface { get; init; }

    /// <summary>What the user wants, when known up front (also <see cref="Interaction.SetIntent"/>).</summary>
    public string? Intent { get; init; }

    /// <summary>Sent as <c>trace_id</c> (also <see cref="Interaction.SetTraceId"/>).</summary>
    public string? TraceId { get; init; }

    /// <summary><c>user</c> (default) or <c>system</c>.</summary>
    public string? Trigger { get; init; }

    /// <summary>Customer, workspace or tenant (<c>account_id</c>).</summary>
    public string? AccountId { get; init; }

    /// <summary>The human the work is for (<c>on_behalf_of</c>), not the actor.</summary>
    public string? OnBehalfOf { get; init; }

    /// <summary>Why the run started (<c>trigger_source</c>).</summary>
    public string? TriggerSource { get; init; }

    /// <summary>The update that started the run (<c>trigger_event_id</c>).</summary>
    public string? TriggerEventId { get; init; }

    /// <summary>The job being run (<c>task_name</c>).</summary>
    public string? TaskName { get; init; }

    /// <summary>The interaction that started this one (<c>parent_interaction_id</c>).</summary>
    public string? ParentInteractionId { get; init; }

    /// <summary>The agent or feature release that answers (<c>agent_version</c>).</summary>
    public string? AgentVersion { get; init; }

    /// <summary>Experiment arm or rollout variant (<c>variant</c>).</summary>
    public string? Variant { get; init; }

    /// <summary>RudderStack client for this interaction's events.</summary>
    public IRudderAnalyticsClient? Analytics { get; init; }

    /// <summary>Overrides <see cref="AIOptions.CaptureContent"/> for this interaction.</summary>
    public CaptureContentPolicy? CaptureContent { get; init; }

    /// <summary>Overrides <see cref="AIOptions.ToolBreakdown"/> for this interaction, both ways.</summary>
    public bool? ToolBreakdown { get; init; }

    /// <summary>Classify this interaction when a classifier is configured; on for <c>user</c>, off for <c>system</c>.</summary>
    public bool? Classify { get; init; }

    /// <summary>Overrides <see cref="AIOptions.IdentityFromCookies"/>.</summary>
    public bool? IdentityFromCookies { get; init; }

    /// <summary>Extra message context merged into every event; from the context when unset.</summary>
    public IReadOnlyDictionary<string, object?>? Context { get; init; }

    /// <summary>The RudderStack cookies as a name-to-value map; wins over the context's.</summary>
    public IReadOnlyDictionary<string, string>? Cookies { get; init; }

    /// <summary>The RudderStack cookies as a <c>Cookie</c> header; wins over the context's.</summary>
    public string? CookieHeader { get; init; }

    /// <summary><c>input_method</c> on the prompt event (<c>text</c>, <c>voice</c>, <c>button</c>).</summary>
    public string? InputMethod { get; init; }

    /// <summary>The prompt: sent as <c>prompt_text</c> only with content capture on.</summary>
    public string? PromptText { get; init; }

    /// <summary><c>attachment_count</c> on the prompt event; a negative count is left out.</summary>
    public int? AttachmentCount { get; init; }

    /// <summary><c>attachment_types</c>: <c>image</c>, <c>audio</c>, <c>video</c>, <c>pdf</c>, else <c>file</c>.</summary>
    public IReadOnlyList<string>? AttachmentTypes { get; init; }

    /// <summary>
    /// Continues a paused run from its snapshot (<see cref="Interaction.Pause"/>): the same IDs and identity, no prompt event.
    /// A snapshot that is not valid is ignored with a warning and a fresh interaction starts.
    /// </summary>
    public PausedInteraction? Resume { get; init; }

    /// <summary>Send <c>ai_user_prompt_created</c> for a <c>user</c> interaction (default true).</summary>
    public bool EmitPrompt { get; init; } = true;

    /// <summary>The options without the cookies or the <c>Cookie</c> header, which carry credentials.</summary>
    /// <returns>The text.</returns>
    public override string ToString() =>
        $"InteractionOptions {{ UserId = {UserId}, AnonymousId = {AnonymousId}, ConversationId = {ConversationId}, InteractionId = {InteractionId}, " +
        $"Feature = {Feature}, Surface = {Surface}, AccountId = {AccountId}, OnBehalfOf = {OnBehalfOf}, AgentVersion = {AgentVersion}, Variant = {Variant} }}";
}
