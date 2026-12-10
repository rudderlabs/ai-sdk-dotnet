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
        // The interaction's cookie session goes after the app's own walk, so the app's bound never cuts it.
        if (app is SessionContext withSession) return Build(withSession.App, withSession.SessionId, report);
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

/// <summary>
/// An interaction's context: the app's map read through, plus the cookie session as <c>sessionId</c> unless the map has
/// that key. Nothing is copied, so each event's walk reads the app's entries within its own bound.
/// </summary>
internal sealed class SessionContext(IReadOnlyDictionary<string, object?>? app, long sessionId) : IReadOnlyDictionary<string, object?>
{
    internal IReadOnlyDictionary<string, object?>? App => app;

    internal long SessionId => sessionId;

    public object? this[string key] => TryGetValue(key, out var value) ? value : throw new KeyNotFoundException(key);

    public IEnumerable<string> Keys => this.Select(entry => entry.Key);

    public IEnumerable<object?> Values => this.Select(entry => entry.Value);

    public int Count => (app?.Count ?? 0) + (AppSession ? 0 : 1);

    public bool ContainsKey(string key) => key == MessageContext.SessionIdKey || app?.ContainsKey(key) == true;

    public bool TryGetValue(string key, out object? value)
    {
        value = null;
        if (app?.TryGetValue(key, out value) == true) return true;
        if (key != MessageContext.SessionIdKey) return false;
        value = sessionId;
        return true;
    }

    public IEnumerator<KeyValuePair<string, object?>> GetEnumerator()
    {
        if (app is not null)
        {
            foreach (var entry in app) yield return entry;
        }
        if (!AppSession) yield return new(MessageContext.SessionIdKey, sessionId);
    }

    System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();

    private bool AppSession => app?.ContainsKey(MessageContext.SessionIdKey) == true;
}
