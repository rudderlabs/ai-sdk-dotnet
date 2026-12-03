extern alias Rudder;

using System.Text.Json.Nodes;
using Rudder::RudderStack;
using Rudder::RudderStack.Model;
using Rudder::RudderStack.Stats;
using RudderStack.AI.Testing;

namespace RudderStack.AI.TestKit;

/// <summary>
/// A <see cref="Recorder"/> that can also run an action once, synchronously, inside delivery of the next track event with
/// a given name, as an analytics client's callback would (the pause-segments <c>on_event</c> step). <see cref="Recorder"/>
/// is sealed, so this wraps one.
/// </summary>
public sealed class HookedRecorder : IRudderAnalyticsClient
{
    private readonly Recorder inner = new();
    private readonly List<(string Event, Action Run)> hooks = [];

    /// <summary>The recorded messages, oldest first.</summary>
    public IReadOnlyList<JsonObject> Tracks => inner.Tracks;

    /// <inheritdoc />
    public Statistics Statistics { get; set; } = new();

    /// <inheritdoc />
    public string WriteKey => "hooked-recorder";

    /// <inheritdoc />
    public RudderConfig Config { get; } = new(send: false);

    /// <summary>Never raised: nothing is sent.</summary>
    public event FailedHandler? Failed { add { } remove { } }

    /// <summary>Never raised: nothing is sent.</summary>
    public event SucceededHandler? Succeeded { add { } remove { } }

    /// <summary>Runs <paramref name="run"/> once, right after the next track event named <paramref name="eventName"/> is recorded.</summary>
    /// <param name="eventName">The event name.</param>
    /// <param name="run">The action; an exception it throws goes back into the track call.</param>
    public void OnNext(string eventName, Action run)
    {
        ArgumentNullException.ThrowIfNull(run);
        lock (hooks) hooks.Add((eventName, run));
    }

    /// <inheritdoc />
    public void Track(string userId, string eventName) => Track(userId, eventName, null!, null!);

    /// <inheritdoc />
    public void Track(string userId, string eventName, IDictionary<string, object> properties) => Track(userId, eventName, properties, null!);

    /// <inheritdoc />
    public void Track(string userId, string eventName, RudderOptions options) => Track(userId, eventName, null!, options);

    /// <inheritdoc />
    public void Track(string userId, string eventName, IDictionary<string, object> properties, RudderOptions options)
    {
        inner.Track(userId, eventName, properties, options);
        Action? run = null;
        lock (hooks)
        {
            var at = hooks.FindIndex(h => h.Event == eventName);
            if (at >= 0)
            {
                run = hooks[at].Run;
                hooks.RemoveAt(at);
            }
        }
        run?.Invoke();
    }

    /// <inheritdoc />
    public void Flush()
    {
    }

    /// <inheritdoc />
    public void Dispose()
    {
    }

    /// <inheritdoc />
    public void Identify(string userId, IDictionary<string, object> traits) => throw Unsupported();

    /// <inheritdoc />
    public void Identify(string userId, IDictionary<string, object> traits, RudderOptions options) => throw Unsupported();

    /// <inheritdoc />
    public void Group(string userId, string groupId, RudderOptions options) => throw Unsupported();

    /// <inheritdoc />
    public void Group(string userId, string groupId, IDictionary<string, object> traits) => throw Unsupported();

    /// <inheritdoc />
    public void Group(string userId, string groupId, IDictionary<string, object> traits, RudderOptions options) => throw Unsupported();

    /// <inheritdoc />
    public void Alias(string previousId, string userId) => throw Unsupported();

    /// <inheritdoc />
    public void Alias(string previousId, string userId, RudderOptions options) => throw Unsupported();

    /// <inheritdoc />
    public void Page(string userId, string name) => throw Unsupported();

    /// <inheritdoc />
    public void Page(string userId, string name, RudderOptions options) => throw Unsupported();

    /// <inheritdoc />
    public void Page(string userId, string name, string category) => throw Unsupported();

    /// <inheritdoc />
    public void Page(string userId, string name, IDictionary<string, object> properties) => throw Unsupported();

    /// <inheritdoc />
    public void Page(string userId, string name, IDictionary<string, object> properties, RudderOptions options) => throw Unsupported();

    /// <inheritdoc />
    public void Page(string userId, string name, string category, IDictionary<string, object> properties, RudderOptions options) => throw Unsupported();

    /// <inheritdoc />
    public void Screen(string userId, string name) => throw Unsupported();

    /// <inheritdoc />
    public void Screen(string userId, string name, RudderOptions options) => throw Unsupported();

    /// <inheritdoc />
    public void Screen(string userId, string name, string category) => throw Unsupported();

    /// <inheritdoc />
    public void Screen(string userId, string name, IDictionary<string, object> properties) => throw Unsupported();

    /// <inheritdoc />
    public void Screen(string userId, string name, IDictionary<string, object> properties, RudderOptions options) => throw Unsupported();

    /// <inheritdoc />
    public void Screen(string userId, string name, string category, IDictionary<string, object> properties, RudderOptions options) => throw Unsupported();

    private static NotSupportedException Unsupported() => new("HookedRecorder records Track only");
}
