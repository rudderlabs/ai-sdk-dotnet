extern alias Rudder;

using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Newtonsoft.Json;
using Rudder::RudderStack;
using Rudder::RudderStack.Model;
using Rudder::RudderStack.Stats;

namespace RudderStack.AI.Testing;

/// <summary>
/// A RudderStack client for tests and capture runs: keeps each <c>Track</c> as the message the RudderAnalytics client
/// would send (serialised the same way), and appends it to a JSONL file when given one. Sends nothing; use it in the
/// harness or test that drives your app, never in production.
/// </summary>
/// <example>
/// <code>
/// var recorder = new Recorder("events.jsonl");
/// RudderStackAI.Configure(o =&gt; o.Analytics = recorder);
/// </code>
/// </example>
/// <remarks>
/// Each line is <c>{"type":"track", ...}</c> with the fields that are set: <c>userId</c>, <c>anonymousId</c>,
/// <c>event</c>, <c>properties</c>, <c>context</c>, <c>timestamp</c>, and <c>integrations</c> when not empty.
/// Only <c>Track</c> is recorded; the other calls throw <see cref="NotSupportedException"/>.
/// </remarks>
public sealed class Recorder : IRudderAnalyticsClient
{
    private static readonly JsonDocumentOptions ParseOptions = new() { MaxDepth = 512 };
    private static readonly UTF8Encoding Utf8 = new(encoderShouldEmitUTF8Identifier: false);
    private readonly object gate = new();
    private readonly List<JsonObject> tracks = [];

    /// <summary>A recorder that keeps the messages in memory only (<see cref="Tracks"/>).</summary>
    public Recorder()
    {
    }

    /// <summary>A recorder that also appends each message to <paramref name="path"/> as one JSON line.</summary>
    /// <param name="path">
    /// The JSONL file; created here, so a run that sends nothing still leaves a capture, and never truncated. An existing
    /// capture without a final line break gets one.
    /// </param>
    public Recorder(string path)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        Path = path;
        using var file = new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite);
        if (file.Length == 0) return;
        file.Seek(-1, SeekOrigin.End);
        if (file.ReadByte() is not ('\n' or '\r')) file.WriteByte((byte)'\n');
    }

    /// <summary>The JSONL file messages are appended to, or <see langword="null"/>.</summary>
    public string? Path { get; }

    /// <summary>The recorded messages, oldest first, as JSON.</summary>
    public IReadOnlyList<JsonObject> Tracks
    {
        get
        {
            lock (gate) return [.. tracks];
        }
    }

    /// <inheritdoc />
    public Statistics Statistics { get; set; } = new();

    /// <inheritdoc />
    public string WriteKey => "recorder";

    /// <inheritdoc />
    public RudderConfig Config { get; } = new(send: false);

    /// <summary>Never raised: nothing is sent.</summary>
    public event FailedHandler? Failed
    {
        add { }
        remove { }
    }

    /// <summary>Never raised: nothing is sent.</summary>
    public event SucceededHandler? Succeeded
    {
        add { }
        remove { }
    }

    /// <inheritdoc />
    public void Track(string userId, string eventName) => Track(userId, eventName, null!, null!);

    /// <inheritdoc />
    public void Track(string userId, string eventName, IDictionary<string, object> properties) => Track(userId, eventName, properties, null!);

    /// <inheritdoc />
    public void Track(string userId, string eventName, RudderOptions options) => Track(userId, eventName, null!, options);

    /// <summary>Records the message the client would send.</summary>
    /// <param name="userId">The user ID.</param>
    /// <param name="eventName">The event name.</param>
    /// <param name="properties">The event properties.</param>
    /// <param name="options">Anonymous ID, timestamp, context and integrations.</param>
    /// <exception cref="InvalidOperationException">No user or anonymous ID, or no event name, as the client throws.</exception>
    public void Track(string userId, string eventName, IDictionary<string, object> properties, RudderOptions options)
    {
        if (string.IsNullOrEmpty(userId) && string.IsNullOrEmpty(options?.AnonymousId))
            throw new InvalidOperationException("Please supply a valid userId or anonymousId to call #Track.");
        if (string.IsNullOrEmpty(eventName))
            throw new InvalidOperationException("Please supply a valid event to call #Track.");

        var message = new Dictionary<string, object>(StringComparer.Ordinal) { ["type"] = "track" };
        if (userId is not null) message["userId"] = userId;
        if (options?.AnonymousId is { } anonymousId) message["anonymousId"] = anonymousId;
        message["event"] = eventName;
        message["properties"] = properties ?? new Dictionary<string, object>();
        message["context"] = options?.Context ?? new RudderContext();
        message["timestamp"] = (options?.Timestamp ?? DateTime.UtcNow).ToString("o", CultureInfo.InvariantCulture);
        if (options?.Integrations is { Count: > 0 } integrations) message["integrations"] = integrations;

        var line = JsonConvert.SerializeObject(message, Formatting.None);
        var parsed = JsonNode.Parse(line, null, ParseOptions)!.AsObject();
        lock (gate)
        {
            if (Path is not null) File.AppendAllText(Path, line + "\n", Utf8);
            tracks.Add(parsed);
        }
    }

    /// <summary>Nothing is queued: returns at once.</summary>
    public void Flush()
    {
    }

    /// <summary>Nothing to release.</summary>
    public void Dispose()
    {
    }

    /// <summary>Not recorded.</summary>
    /// <param name="userId">Unused.</param>
    /// <param name="traits">Unused.</param>
    /// <exception cref="NotSupportedException">Always.</exception>
    public void Identify(string userId, IDictionary<string, object> traits) => throw Unsupported();

    /// <summary>Not recorded.</summary>
    /// <param name="userId">Unused.</param>
    /// <param name="traits">Unused.</param>
    /// <param name="options">Unused.</param>
    /// <exception cref="NotSupportedException">Always.</exception>
    public void Identify(string userId, IDictionary<string, object> traits, RudderOptions options) => throw Unsupported();

    /// <summary>Not recorded.</summary>
    /// <param name="userId">Unused.</param>
    /// <param name="groupId">Unused.</param>
    /// <param name="options">Unused.</param>
    /// <exception cref="NotSupportedException">Always.</exception>
    public void Group(string userId, string groupId, RudderOptions options) => throw Unsupported();

    /// <summary>Not recorded.</summary>
    /// <param name="userId">Unused.</param>
    /// <param name="groupId">Unused.</param>
    /// <param name="traits">Unused.</param>
    /// <exception cref="NotSupportedException">Always.</exception>
    public void Group(string userId, string groupId, IDictionary<string, object> traits) => throw Unsupported();

    /// <summary>Not recorded.</summary>
    /// <param name="userId">Unused.</param>
    /// <param name="groupId">Unused.</param>
    /// <param name="traits">Unused.</param>
    /// <param name="options">Unused.</param>
    /// <exception cref="NotSupportedException">Always.</exception>
    public void Group(string userId, string groupId, IDictionary<string, object> traits, RudderOptions options) => throw Unsupported();

    /// <summary>Not recorded.</summary>
    /// <param name="previousId">Unused.</param>
    /// <param name="userId">Unused.</param>
    /// <exception cref="NotSupportedException">Always.</exception>
    public void Alias(string previousId, string userId) => throw Unsupported();

    /// <summary>Not recorded.</summary>
    /// <param name="previousId">Unused.</param>
    /// <param name="userId">Unused.</param>
    /// <param name="options">Unused.</param>
    /// <exception cref="NotSupportedException">Always.</exception>
    public void Alias(string previousId, string userId, RudderOptions options) => throw Unsupported();

    /// <summary>Not recorded.</summary>
    /// <param name="userId">Unused.</param>
    /// <param name="name">Unused.</param>
    /// <exception cref="NotSupportedException">Always.</exception>
    public void Page(string userId, string name) => throw Unsupported();

    /// <summary>Not recorded.</summary>
    /// <param name="userId">Unused.</param>
    /// <param name="name">Unused.</param>
    /// <param name="options">Unused.</param>
    /// <exception cref="NotSupportedException">Always.</exception>
    public void Page(string userId, string name, RudderOptions options) => throw Unsupported();

    /// <summary>Not recorded.</summary>
    /// <param name="userId">Unused.</param>
    /// <param name="name">Unused.</param>
    /// <param name="category">Unused.</param>
    /// <exception cref="NotSupportedException">Always.</exception>
    public void Page(string userId, string name, string category) => throw Unsupported();

    /// <summary>Not recorded.</summary>
    /// <param name="userId">Unused.</param>
    /// <param name="name">Unused.</param>
    /// <param name="properties">Unused.</param>
    /// <exception cref="NotSupportedException">Always.</exception>
    public void Page(string userId, string name, IDictionary<string, object> properties) => throw Unsupported();

    /// <summary>Not recorded.</summary>
    /// <param name="userId">Unused.</param>
    /// <param name="name">Unused.</param>
    /// <param name="properties">Unused.</param>
    /// <param name="options">Unused.</param>
    /// <exception cref="NotSupportedException">Always.</exception>
    public void Page(string userId, string name, IDictionary<string, object> properties, RudderOptions options) => throw Unsupported();

    /// <summary>Not recorded.</summary>
    /// <param name="userId">Unused.</param>
    /// <param name="name">Unused.</param>
    /// <param name="category">Unused.</param>
    /// <param name="properties">Unused.</param>
    /// <param name="options">Unused.</param>
    /// <exception cref="NotSupportedException">Always.</exception>
    public void Page(string userId, string name, string category, IDictionary<string, object> properties, RudderOptions options) => throw Unsupported();

    /// <summary>Not recorded.</summary>
    /// <param name="userId">Unused.</param>
    /// <param name="name">Unused.</param>
    /// <exception cref="NotSupportedException">Always.</exception>
    public void Screen(string userId, string name) => throw Unsupported();

    /// <summary>Not recorded.</summary>
    /// <param name="userId">Unused.</param>
    /// <param name="name">Unused.</param>
    /// <param name="options">Unused.</param>
    /// <exception cref="NotSupportedException">Always.</exception>
    public void Screen(string userId, string name, RudderOptions options) => throw Unsupported();

    /// <summary>Not recorded.</summary>
    /// <param name="userId">Unused.</param>
    /// <param name="name">Unused.</param>
    /// <param name="category">Unused.</param>
    /// <exception cref="NotSupportedException">Always.</exception>
    public void Screen(string userId, string name, string category) => throw Unsupported();

    /// <summary>Not recorded.</summary>
    /// <param name="userId">Unused.</param>
    /// <param name="name">Unused.</param>
    /// <param name="properties">Unused.</param>
    /// <exception cref="NotSupportedException">Always.</exception>
    public void Screen(string userId, string name, IDictionary<string, object> properties) => throw Unsupported();

    /// <summary>Not recorded.</summary>
    /// <param name="userId">Unused.</param>
    /// <param name="name">Unused.</param>
    /// <param name="properties">Unused.</param>
    /// <param name="options">Unused.</param>
    /// <exception cref="NotSupportedException">Always.</exception>
    public void Screen(string userId, string name, IDictionary<string, object> properties, RudderOptions options) => throw Unsupported();

    /// <summary>Not recorded.</summary>
    /// <param name="userId">Unused.</param>
    /// <param name="name">Unused.</param>
    /// <param name="category">Unused.</param>
    /// <param name="properties">Unused.</param>
    /// <param name="options">Unused.</param>
    /// <exception cref="NotSupportedException">Always.</exception>
    public void Screen(string userId, string name, string category, IDictionary<string, object> properties, RudderOptions options) => throw Unsupported();

    private static NotSupportedException Unsupported() => new("Recorder records Track calls only");
}
