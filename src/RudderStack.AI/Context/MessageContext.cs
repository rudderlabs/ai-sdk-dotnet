using System.Text.Json.Nodes;

namespace RudderStack.AI;

/// <summary>
/// The app's message context (<see cref="AIContextValues.Context"/> or an interaction's own) as events send it, copied
/// through <see cref="ValueCapture.AppMap"/>: the map is level 1, and a cycle or a container deeper than 64 levels is
/// left out (key or element dropped). The emit path turns it into plain values for the client.
/// </summary>
internal static class MessageContext
{
    internal const string SessionIdKey = "sessionId";

    /// <summary>
    /// The app's context with the cookie session as <c>sessionId</c> unless the app's map has that key. The key is looked
    /// up by key before the walk, so a <c>sessionId</c> the copy drops, or never reaches because an entry before it fails,
    /// still hides the cookie session. <paramref name="report"/> is the event's shared capture report. Never throws.
    /// </summary>
    internal static JsonObject? Build(IReadOnlyDictionary<string, object?>? app, long? sessionId, CaptureReport? report = null)
    {
        var appSession = false;
        try
        {
            if (app is null) return SessionOnly(sessionId);
            appSession = app.ContainsKey(SessionIdKey);
            // The app's map itself is the walk's root, so a value that refers back to it is a cycle.
            var output = ValueCapture.AppMap(app, report: report);
            if (sessionId is { } id && !appSession) output[SessionIdKey] = id;
            return output;
        }
        catch (Exception ex)
        {
            // The app's map itself could not be read: nothing of it is sent.
            ErrorReporter.Report(ErrorKind.Internal, "context", ex);
            return appSession ? null : SessionOnly(sessionId);
        }
    }

    private static JsonObject? SessionOnly(long? sessionId) => sessionId is { } id ? new JsonObject { [SessionIdKey] = id } : null;
}
