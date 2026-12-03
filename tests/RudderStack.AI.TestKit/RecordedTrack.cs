using System.Text.Json.Nodes;

namespace RudderStack.AI.TestKit;

/// <summary>One track call as the RudderStack client would send it.</summary>
/// <param name="UserId">The <c>userId</c>, or null when unset.</param>
/// <param name="AnonymousId">The <c>anonymousId</c>, or null when unset.</param>
/// <param name="Event">The event name.</param>
/// <param name="Properties">The event properties.</param>
/// <param name="Context">The message context, <c>wrapperLibrary</c> included.</param>
/// <param name="Timestamp">The message timestamp (ISO 8601), or null when unset.</param>
public sealed record RecordedTrack(
    string? UserId, string? AnonymousId, string Event, JsonObject Properties, JsonObject Context, string? Timestamp)
{
    /// <summary>The track call in <paramref name="wire"/>, a message as the client sends it (as <c>Recorder</c> keeps it); other fields are ignored.</summary>
    public static RecordedTrack FromWire(JsonObject wire)
    {
        ArgumentNullException.ThrowIfNull(wire);
        return new RecordedTrack(
            Text(wire, "userId"),
            Text(wire, "anonymousId"),
            Text(wire, "event") ?? throw new ArgumentException("the message has no event", nameof(wire)),
            wire["properties"] is JsonObject properties ? (JsonObject)properties.DeepClone() : new JsonObject(),
            wire["context"] is JsonObject context ? (JsonObject)context.DeepClone() : new JsonObject(),
            Text(wire, "timestamp"));
    }

    private static string? Text(JsonObject wire, string key) =>
        wire[key] is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

    /// <summary>The message as JSON (<c>userId</c>, <c>anonymousId</c>, <c>event</c>, <c>properties</c>, <c>context</c>, <c>timestamp</c>); unset fields are left out.</summary>
    public JsonObject ToWire()
    {
        var wire = new JsonObject();
        if (UserId is not null) wire["userId"] = UserId;
        if (AnonymousId is not null) wire["anonymousId"] = AnonymousId;
        wire["event"] = Event;
        wire["properties"] = Properties.DeepClone();
        wire["context"] = Context.DeepClone();
        if (Timestamp is not null) wire["timestamp"] = Timestamp;
        return wire;
    }
}
