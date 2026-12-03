extern alias Rudder;

using Rudder::RudderStack;

namespace RudderStack.AI;

/// <summary>
/// Request-wide defaults for the interactions and tracking calls made inside
/// <see cref="RudderStackAI.UseContext(AIContextValues)"/>: identity, conversation, feature, the RudderStack client and extra
/// message context. A property left <see langword="null"/> or empty inherits from an enclosing scope; options given to an
/// interaction or tracking call always win.
/// </summary>
public sealed record AIContextValues
{
    /// <summary>The signed-in user (<c>userId</c>).</summary>
    public string? UserId { get; init; }

    /// <summary>The visitor's anonymous ID (<c>anonymousId</c>). An explicit anonymous visitor never takes the cookie <c>userId</c>.</summary>
    public string? AnonymousId { get; init; }

    /// <summary>The conversation the interactions belong to (<c>conversation_id</c>).</summary>
    public string? ConversationId { get; init; }

    /// <summary>The product feature using AI (<c>feature</c>).</summary>
    public string? Feature { get; init; }

    /// <summary>The customer, workspace or tenant the work is for (<c>account_id</c>).</summary>
    public string? AccountId { get; init; }

    /// <summary>The human who requested or owns the work (<c>on_behalf_of</c>); not the actor.</summary>
    public string? OnBehalfOf { get; init; }

    /// <summary>Where the user met the AI (<c>surface</c>): <c>web</c>, <c>mobile</c>, <c>slack</c>, <c>api</c>...</summary>
    public string? Surface { get; init; }

    /// <summary>The version of the agent or AI feature that answers (<c>agent_version</c>), as you name it.</summary>
    public string? AgentVersion { get; init; }

    /// <summary>The experiment arm or rollout variant (<c>variant</c>), for example <c>control</c>.</summary>
    public string? Variant { get; init; }

    /// <summary>The RudderStack client for events sent in this scope, instead of <see cref="AIOptions.Analytics"/>.</summary>
    public IRudderAnalyticsClient? Analytics { get; init; }

    /// <summary>
    /// Extra message context merged into every event, such as <c>{ "app": { "build": "7" } }</c>. A set value replaces the
    /// enclosing scope's. A <c>sessionId</c> key wins over the cookie session. Values are read when events are sent.
    /// </summary>
    public IReadOnlyDictionary<string, object?>? Context { get; init; }

    /// <summary>
    /// The request's cookies by name (raw or URL-decoded values). Only the RudderStack JavaScript SDK cookies
    /// (<c>rl_anonymous_id</c>, <c>rl_user_id</c>, <c>rl_session</c>) are kept: they supply <c>anonymousId</c>,
    /// <c>context.sessionId</c> and a fallback <c>userId</c>. Wins over <see cref="CookieHeader"/> for the same name.
    /// </summary>
    public IReadOnlyDictionary<string, string>? Cookies { get; init; }

    /// <summary>The request's raw <c>Cookie</c> header, read like <see cref="Cookies"/>.</summary>
    public string? CookieHeader { get; init; }

    /// <summary>
    /// Tells whether the client went away (the request was aborted), read when an interaction ends: <see langword="true"/>
    /// adds <c>client_disconnected: true</c>. For ASP.NET Core: <c>() =&gt; httpContext.RequestAborted.IsCancellationRequested</c>.
    /// </summary>
    public Func<bool>? Disconnected { get; init; }

    /// <summary>The identity and field values; never the cookies or the <c>Cookie</c> header, which carry credentials.</summary>
    /// <returns>The text.</returns>
    public override string ToString() =>
        $"AIContextValues {{ UserId = {UserId}, AnonymousId = {AnonymousId}, ConversationId = {ConversationId}, Feature = {Feature}, " +
        $"AccountId = {AccountId}, OnBehalfOf = {OnBehalfOf}, Surface = {Surface}, AgentVersion = {AgentVersion}, Variant = {Variant} }}";

    // An interaction's own IdentityFromCookies, between an explicit input and the configured one (Node's middle tier).
    internal bool? IdentityFromCookies { get; init; }
}
