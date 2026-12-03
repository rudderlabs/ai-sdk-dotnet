namespace RudderStack.AI;

/// <summary>Warnings on stderr, prefixed <c>[rudderstack-ai]</c>; never an exception's message or a payload.</summary>
internal static class Warnings
{
    /// <summary>Key of the warning that no client is configured; rearmed when <see cref="AIOptions.Analytics"/> changes.</summary>
    internal const string NoClient = "no-client";

    /// <summary>Key of the warning that a client's <c>Track</c> threw; rearmed when <see cref="AIOptions.Analytics"/> changes.</summary>
    internal const string TrackFailed = "track-failed";

    private static readonly object Gate = new();
    private static readonly Dictionary<string, long> Warned = new(StringComparer.Ordinal);

    /// <summary>Where warnings go (stderr, like Node's <c>console.warn</c>); tests replace it.</summary>
    internal static Action<string> Sink { get; set; } = DebugLog.WriteToStderr;

    internal static void Write(string message) => DebugLog.Emit(Sink, message);

    /// <summary>
    /// Warns once per <paramref name="key"/> per process, or again once <paramref name="every"/> has passed since the last
    /// warning; otherwise writes a debug line.
    /// </summary>
    internal static void Once(string key, string message, TimeSpan? every = null)
    {
        var clock = RudderStackAI.Clock;
        var now = clock.GetTimestamp();
        bool warn;
        lock (Gate)
        {
            warn = !Warned.TryGetValue(key, out var last) || (every is { } gap && clock.GetElapsedTime(last, now) >= gap);
            if (warn) Warned[key] = now;
        }
        if (warn) Write(message);
        else DebugLog.Write(message);
    }

    /// <summary>Lets the warning of <paramref name="key"/> fire again (the option it is about was configured anew).</summary>
    internal static void Rearm(string key)
    {
        lock (Gate) Warned.Remove(key);
    }

    internal static void ResetForTests()
    {
        lock (Gate) Warned.Clear();
        Sink = DebugLog.WriteToStderr;
    }
}
