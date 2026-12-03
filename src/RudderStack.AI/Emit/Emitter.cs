extern alias Rudder;

using System.Text.Json.Nodes;
using Rudder::RudderStack.Model;

namespace RudderStack.AI;

/// <summary>Sends one AI event: client, sampling, size fitting, then the client's <c>Track</c>. Never throws.</summary>
internal static class Emitter
{
    internal static void Emit(TrackEnvelope e, EmitSource source)
    {
        try
        {
            Send(e, source);
        }
        catch (Exception ex)
        {
            ErrorReporter.Report(ErrorKind.Internal, "emit", ex);
        }
    }

    internal static void ResetForTests()
    {
        FlushCoordinator.ResetForTests();
        ExitFlush.ResetForTests();
    }

    private static void Send(TrackEnvelope e, EmitSource source)
    {
        if (ClientResolver.Resolve(source) is not { } client)
        {
            Warnings.Once(Warnings.NoClient, "no RudderStack client configured (RudderStackAI.Configure(o => o.Analytics = client)); AI events are dropped");
            DebugLog.Write($"dropped {e.Event}");
            return;
        }
        FlushCoordinator.Remember(client);
        var interactionId = e.Properties["interaction_id"] is JsonValue id && id.TryGetValue<string>(out var text) ? text : null;
        if (!Sampler.Keep(e.Event, interactionId, out var rate)) return;

        // Each value is serialised once: the app's code in it runs once, and what was sized is what is sent.
        if (!JsonTree.TrySnapshot(e.Properties, out var snapshot) || snapshot is not Dictionary<string, object?> properties)
        {
            Warnings.Once(EventFitter.DroppedUnserializable, $"{e.Event} could not be serialized; dropped it");
            return;
        }
        // sample_rate is the SDK's: an app-set one is not passed off as a sampling stamp.
        if (properties.ContainsKey("sample_rate")) properties = JsonTree.Without(properties, "sample_rate");
        if (rate is { } r) properties["sample_rate"] = r;
        properties = EventFitter.FitProperties(e.Event, properties);

        var app = AppValues(e.AppContext);
        var outer = e.OuterWrapperLibrary is not null && JsonTree.TrySnapshot(e.OuterWrapperLibrary, out var o) ? o : null;
        outer ??= app?.GetValueOrDefault(WrapperLibrary.Key);
        var userId = string.IsNullOrEmpty(e.UserId) ? null : e.UserId;
        var anonymousId = string.IsNullOrEmpty(e.AnonymousId) ? null : e.AnonymousId;
        if (userId is null && anonymousId is null) anonymousId = RudderStackAI.SystemAnonymousId;
        var message = new MessageDraft(
            userId, anonymousId, e.Event, properties, WrapperLibrary.MessageContext(app, e.Integration, outer), e.Timestamp.UtcDateTime);
        if (!EventFitter.FitMessage(message, e.Integration)) return;

        var options = new RudderOptions().SetTimestamp(message.Timestamp).SetContext(message.Context);
        if (anonymousId is not null) options.SetAnonymousId(anonymousId);
        try
        {
            client.Track(userId, e.Event, message.Properties, options);
        }
        catch (Exception ex)
        {
            Warnings.Once(Warnings.TrackFailed, $"RudderStack client Track failed ({DebugLog.TypeName(ex)}); events may be lost");
            DebugLog.Write("Track threw", ex);
            return;
        }
        FlushCoordinator.Unflushed = true;
        ExitFlush.Arm();
    }

    // An app context without a JSON form (a throwing getter, a cycle) is left out; the event is still sent.
    private static Dictionary<string, object?>? AppValues(JsonObject? context)
    {
        if (context is null) return null;
        if (JsonTree.TrySnapshot(context, out var snapshot)) return snapshot as Dictionary<string, object?>;
        DebugLog.Write("app context left out: it could not be serialized");
        return null;
    }
}
