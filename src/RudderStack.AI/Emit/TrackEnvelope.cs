extern alias Rudder;

using System.Text.Json.Nodes;
using Rudder::RudderStack;

namespace RudderStack.AI;

/// <summary>One AI event, before sampling, size fitting and the client's <c>Track</c>.</summary>
/// <param name="Event">The event name.</param>
/// <param name="Properties">The event properties; serialised once, never changed.</param>
/// <param name="AppContext">The app's message context; serialised once, so a getter in it runs once.</param>
/// <param name="UserId">The user ID; empty means none.</param>
/// <param name="AnonymousId">The anonymous ID; empty means none (<see cref="RudderStackAI.SystemAnonymousId"/> when no user ID either).</param>
/// <param name="Timestamp">When the event happened.</param>
/// <param name="Integration"><c>context.wrapperLibrary.integration</c>; empty means <c>manual</c>.</param>
/// <param name="OuterWrapperLibrary">An outer layer's <c>wrapperLibrary</c>, nested in ours; else the app context's own.</param>
internal sealed record TrackEnvelope(
    string Event,
    JsonObject Properties,
    JsonObject? AppContext,
    string? UserId,
    string? AnonymousId,
    DateTimeOffset Timestamp,
    string Integration,
    JsonObject? OuterWrapperLibrary);

/// <summary>The clients an event may go through, most specific first; the configured one is the fallback.</summary>
internal readonly record struct EmitSource(
    IRudderAnalyticsClient? Interaction = null,
    IRudderAnalyticsClient? Context = null,
    IRudderAnalyticsClient? Integration = null);
