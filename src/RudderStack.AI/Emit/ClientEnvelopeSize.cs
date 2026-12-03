extern alias Rudder;

using System.Globalization;
using System.Text;
using Newtonsoft.Json;
using Rudder::RudderStack.Model;

namespace RudderStack.AI;

/// <summary>
/// A message's size as the RudderAnalytics client serialises its <c>Track</c> action (Newtonsoft.Json, its envelope
/// fields included), counted in UTF-8 bytes: at least the UTF-16 length the client checks against its 32 KiB limit.
/// </summary>
internal static class ClientEnvelopeSize
{
    /// <summary>UTF-8 bytes of the action's JSON; -1 when it cannot be serialised.</summary>
    internal static int Measure(MessageDraft message)
    {
        try
        {
            return Encoding.UTF8.GetByteCount(JsonConvert.SerializeObject(new TrackAction(message)));
        }
        catch (Exception ex)
        {
            DebugLog.Write("message could not be serialized", ex);
            return -1;
        }
    }

    // RudderAnalytics' Track (BaseAction fields included) as it serialises: the messageId is a GUID of the same length.
    private sealed class TrackAction(MessageDraft message)
    {
        [JsonProperty("channel")]
        public string Channel { get; } = "server";

        [JsonProperty("event")]
        public string Event { get; } = message.Event;

        [JsonProperty("properties")]
        public Dictionary<string, object?> Properties { get; } = message.Properties;

        [JsonProperty("type")]
        public string Type { get; } = "track";

        [JsonProperty("messageId")]
        public string MessageId { get; } = Guid.Empty.ToString();

        [JsonProperty("timestamp")]
        public string Timestamp { get; } = message.Timestamp.ToString("o", CultureInfo.InvariantCulture);

        [JsonProperty("context")]
        public RudderContext Context { get; } = message.Context;

        // RudderOptions' default: the SDK sets no integrations.
        [JsonProperty("integrations")]
        public Dict Integrations { get; } = new();

        [JsonProperty("anonymousId")]
        public string? AnonymousId { get; } = message.AnonymousId;

        [JsonProperty("userId")]
        public string? UserId { get; } = message.UserId;
    }
}
