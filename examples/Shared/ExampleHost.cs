extern alias Rudder;

using System.Text.Json;
using System.Text.Json.Nodes;
using RudderStack.AI.TestKit;
using RudderStack.AI.Testing;
using Rudder::RudderStack;

namespace RudderStack.AI.Examples;

/// <summary>
/// What every example repeats. <c>--check</c> (the default) runs offline: a <see cref="Recorder"/> keeps the events, the
/// model is a scripted <see cref="MockLlmHandler"/>, and <see cref="FinishAsync"/> validates every event against the spec
/// schema and fails on any failed <see cref="Check"/>. <c>--live</c> sends events through a real RudderAnalytics client
/// (<c>RUDDERSTACK_WRITE_KEY</c>, <c>RUDDERSTACK_DATA_PLANE_URL</c>) and calls OpenAI (<c>OPENAI_API_KEY</c>).
/// </summary>
public sealed class ExampleHost : IDisposable
{
    private readonly MockLlmHandler? mock;
    private readonly Recorder? recorder;
    private readonly List<string> failures = [];

    private ExampleHost(bool live, string[] args, bool needsOpenAI)
    {
        Live = live;
        Args = args;
        if (live)
        {
            var writeKey = Require("RUDDERSTACK_WRITE_KEY");
            var dataPlane = Require("RUDDERSTACK_DATA_PLANE_URL");
            RudderAnalytics.Initialize(writeKey, new RudderConfig(dataPlaneUrl: dataPlane));
            Client = RudderAnalytics.Client;
            Http = new HttpClient();
            BaseUrl = Environment.GetEnvironmentVariable("OPENAI_BASE_URL") ?? "https://api.openai.com/v1";
            ApiKey = needsOpenAI ? Require("OPENAI_API_KEY") : Environment.GetEnvironmentVariable("OPENAI_API_KEY") ?? "";
            Chat = new ChatApi(Http, BaseUrl, Environment.GetEnvironmentVariable("OPENAI_MODEL") ?? "gpt-4.1-mini", ApiKey);
        }
        else
        {
            mock = new MockLlmHandler();
            recorder = new Recorder();
            Client = recorder;
            Http = new HttpClient(mock, disposeHandler: false);
            BaseUrl = "http://mock.invalid/v1";
            ApiKey = "mock-key";
            Chat = new ChatApi(Http, BaseUrl, "gpt-4.1-mini", "mock-key");
        }
    }

    /// <summary>True under <c>--live</c>.</summary>
    public bool Live { get; }

    /// <summary>The arguments after the mode flag was removed.</summary>
    public string[] Args { get; }

    /// <summary>The client events go through: a <see cref="Recorder"/> in <c>--check</c>, RudderAnalytics under <c>--live</c>.</summary>
    public IRudderAnalyticsClient Client { get; }

    /// <summary>The HTTP client for model calls (the mock in <c>--check</c>).</summary>
    public HttpClient Http { get; }

    /// <summary>The OpenAI-compatible base URL: <c>OPENAI_BASE_URL</c> (default OpenAI) under <c>--live</c>, the mock in <c>--check</c>.</summary>
    public string BaseUrl { get; }

    /// <summary><c>OPENAI_API_KEY</c> under <c>--live</c>, a placeholder in <c>--check</c>.</summary>
    public string ApiKey { get; }

    /// <summary>An OpenAI Chat Completions caller on <see cref="Http"/>.</summary>
    public ChatApi Chat { get; }

    /// <summary>The track calls recorded so far (<c>--check</c> only; empty under <c>--live</c>).</summary>
    public IReadOnlyList<RecordedTrack> Events =>
        recorder is null ? [] : [.. recorder.Tracks.Select(RecordedTrack.FromWire)];

    /// <summary>The recorded events named <paramref name="name"/>, in order.</summary>
    public IReadOnlyList<RecordedTrack> EventsNamed(string name) => [.. Events.Where(e => e.Event == name)];

    /// <summary>Reads <c>--check</c> or <c>--live</c> (exactly one, <c>--check</c> when neither); exits 2 on a bad argument or missing variable.</summary>
    /// <param name="args">The command-line arguments.</param>
    /// <param name="needsOpenAI">False when the example does not call OpenAI (Azure, Ollama, Anthropic): <c>OPENAI_API_KEY</c> is then not required.</param>
    public static ExampleHost Create(string[] args, bool needsOpenAI = true)
    {
        var live = args.Contains("--live");
        if (live && args.Contains("--check"))
        {
            Console.Error.WriteLine("Use --check or --live, not both.");
            Environment.Exit(2);
        }
        return new ExampleHost(live, [.. args.Where(a => a is not ("--live" or "--check"))], needsOpenAI);
    }

    /// <summary>Queues Chat Completions replies for <c>--check</c>; ignored under <c>--live</c>.</summary>
    public void Script(params JsonObject[] replies)
    {
        if (mock is null) return;
        foreach (var reply in replies)
        {
            mock.Script("openai.chat", JsonSerializer.Deserialize<JsonElement>(new JsonObject { ["json"] = reply.DeepClone() }.ToJsonString()));
        }
    }

    /// <summary>Queues raw mock replies (<c>json</c>, <c>sse</c>, <c>hang</c>, <c>status</c>; see FIXTURE-FORMAT.md) on <paramref name="route"/> for <c>--check</c>.</summary>
    public void ScriptRoute(string route, params string[] repliesJson) => mock?.Script(route, [.. repliesJson.Select(r => JsonSerializer.Deserialize<JsonElement>(r))]);

    /// <summary>Requests the mock saw (<c>--check</c> only).</summary>
    public IReadOnlyList<RecordedRequest> Requests => mock?.Requests ?? [];

    /// <summary>
    /// Records a check. Only runs in <c>--check</c>: under <c>--live</c> the model's words and the data plane differ every run.
    /// </summary>
    public void Check(bool condition, string what)
    {
        if (Live || condition) return;
        failures.Add(what);
    }

    /// <summary>Flushes the SDK (and the client within its timeout), so every event has reached it. Call before reading <see cref="Events"/>.</summary>
    public async Task FlushAsync()
    {
        if (!await RudderStackAI.FlushAsync().ConfigureAwait(false)) failures.Add("the SDK flush did not finish in time");
    }

    /// <summary>
    /// The exit code. In <c>--check</c> it validates every event against the schema first and is 1 on any failed
    /// <see cref="Check"/> or invalid event. Under <c>--live</c>, flush failures return 1; otherwise <paramref name="exitCode"/>
    /// wins, and <paramref name="deliveryMessage"/> is printed only on success. Call after <see cref="FlushAsync"/>.
    /// </summary>
    public int Finish(int exitCode = 0, string? deliveryMessage = null)
    {
        if (Live)
        {
            foreach (var failure in failures) Console.Error.WriteLine("FAIL: " + failure);
            if (failures.Count > 0) return 1;
            if (exitCode == 0 && deliveryMessage is not null) Console.WriteLine(deliveryMessage);
            return exitCode;
        }
        var events = Events;
        Check(events.Count > 0, "no events were emitted");
        foreach (var e in events)
        {
            // SchemaValidator compares wrapperLibrary.version with the SDK's own version: never a fixed string, which
            // changes with every release.
            foreach (var error in SchemaValidator.Errors(e.ToWire())) failures.Add($"{e.Event}: {error}");
        }
        foreach (var failure in failures) Console.Error.WriteLine("FAIL: " + failure);
        Console.WriteLine(failures.Count == 0 ? $"OK: {events.Count} events valid" : $"{failures.Count} check(s) failed");
        return failures.Count == 0 && exitCode == 0 ? 0 : 1;
    }

    /// <inheritdoc />
    public void Dispose()
    {
        Http.Dispose();
        mock?.Dispose();
    }

    /// <summary>The value of an environment variable <c>--live</c> needs; exits 2 when it is missing.</summary>
    public static string Require(string name)
    {
        var value = Environment.GetEnvironmentVariable(name);
        if (!string.IsNullOrEmpty(value)) return value;
        Console.Error.WriteLine($"Missing {name}. See examples/README.md.");
        Environment.Exit(2);
        return "";
    }
}

/// <summary>Reads of a recorded event's properties, for <c>--check</c> assertions.</summary>
public static class RecordedTrackExtensions
{
    /// <summary>A string property, or null.</summary>
    public static string? Str(this RecordedTrack track, string key) =>
        track.Properties[key] is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;

    /// <summary>A numeric property, or null.</summary>
    public static double? Num(this RecordedTrack track, string key) =>
        track.Properties[key] is JsonValue v && v.TryGetValue<double>(out var n) ? n : null;
}
