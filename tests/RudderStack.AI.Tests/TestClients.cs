extern alias Rudder;

using System.IO.Compression;
using System.Net;
using System.Net.Sockets;
using System.Text.Json.Nodes;
using Rudder::RudderStack;
using Rudder::RudderStack.Model;
using Rudder::RudderStack.Stats;

namespace RudderStack.AI.Tests;

/// <summary>A client that keeps each Track call's raw arguments; <see cref="OnFlush"/> decides what Flush does.</summary>
internal sealed class TestClient : IRudderAnalyticsClient
{
    private int flushes;

    public List<(string? UserId, string Event, IDictionary<string, object>? Properties, RudderOptions? Options)> Tracks { get; } = [];

    public Action? OnFlush { get; set; }

    public Action? OnTrack { get; set; }

    public int Flushes => Volatile.Read(ref flushes);

    public Statistics Statistics { get; set; } = new();

    public string WriteKey => "test";

    public RudderConfig Config { get; } = new(send: false);

    public event FailedHandler? Failed { add { } remove { } }

    public event SucceededHandler? Succeeded { add { } remove { } }

    public void Track(string userId, string eventName) => Track(userId, eventName, null!, null!);

    public void Track(string userId, string eventName, IDictionary<string, object> properties) => Track(userId, eventName, properties, null!);

    public void Track(string userId, string eventName, RudderOptions options) => Track(userId, eventName, null!, options);

    public void Track(string userId, string eventName, IDictionary<string, object> properties, RudderOptions options)
    {
        OnTrack?.Invoke();
        lock (Tracks) Tracks.Add((userId, eventName, properties, options));
    }

    public void Flush()
    {
        Interlocked.Increment(ref flushes);
        OnFlush?.Invoke();
    }

    public int Disposals { get; private set; }

    public void Dispose() => Disposals++;

    public void Identify(string userId, IDictionary<string, object> traits) => throw new NotSupportedException();

    public void Identify(string userId, IDictionary<string, object> traits, RudderOptions options) => throw new NotSupportedException();

    public void Group(string userId, string groupId, RudderOptions options) => throw new NotSupportedException();

    public void Group(string userId, string groupId, IDictionary<string, object> traits) => throw new NotSupportedException();

    public void Group(string userId, string groupId, IDictionary<string, object> traits, RudderOptions options) => throw new NotSupportedException();

    public void Alias(string previousId, string userId) => throw new NotSupportedException();

    public void Alias(string previousId, string userId, RudderOptions options) => throw new NotSupportedException();

    public void Page(string userId, string name) => throw new NotSupportedException();

    public void Page(string userId, string name, RudderOptions options) => throw new NotSupportedException();

    public void Page(string userId, string name, string category) => throw new NotSupportedException();

    public void Page(string userId, string name, IDictionary<string, object> properties) => throw new NotSupportedException();

    public void Page(string userId, string name, IDictionary<string, object> properties, RudderOptions options) => throw new NotSupportedException();

    public void Page(string userId, string name, string category, IDictionary<string, object> properties, RudderOptions options) => throw new NotSupportedException();

    public void Screen(string userId, string name) => throw new NotSupportedException();

    public void Screen(string userId, string name, RudderOptions options) => throw new NotSupportedException();

    public void Screen(string userId, string name, string category) => throw new NotSupportedException();

    public void Screen(string userId, string name, IDictionary<string, object> properties) => throw new NotSupportedException();

    public void Screen(string userId, string name, IDictionary<string, object> properties, RudderOptions options) => throw new NotSupportedException();

    public void Screen(string userId, string name, string category, IDictionary<string, object> properties, RudderOptions options) => throw new NotSupportedException();
}

/// <summary>A RudderStack data plane on 127.0.0.1 that accepts <c>/v1/batch</c> and keeps every event it was sent.</summary>
internal sealed class LocalDataPlane : IDisposable
{
    private readonly HttpListener listener = new();
    private readonly Task serving;
    private readonly List<JsonObject> events = [];
    private int requests;

    public LocalDataPlane()
    {
        var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        var port = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();
        Url = $"http://127.0.0.1:{port}";
        listener.Prefixes.Add(Url + "/");
        listener.Start();
        serving = Task.Run(ServeAsync);
    }

    public string Url { get; }

    public int Requests => Volatile.Read(ref requests);

    public IReadOnlyList<JsonObject> Events
    {
        get
        {
            lock (events) return [.. events];
        }
    }

    public void Dispose()
    {
        listener.Stop();
        listener.Close();
        serving.Wait(TimeSpan.FromSeconds(5));
    }

    private async Task ServeAsync()
    {
        while (listener.IsListening)
        {
            HttpListenerContext context;
            try
            {
                context = await listener.GetContextAsync().ConfigureAwait(false);
            }
            catch (Exception e) when (e is HttpListenerException or ObjectDisposedException or InvalidOperationException)
            {
                return;
            }
            var body = context.Request.InputStream;
            if (string.Equals(context.Request.Headers["Content-Encoding"], "gzip", StringComparison.OrdinalIgnoreCase))
            {
                body = new GZipStream(body, CompressionMode.Decompress);
            }
            using (var reader = new StreamReader(body))
            {
                var batch = JsonNode.Parse(await reader.ReadToEndAsync().ConfigureAwait(false))!["batch"]!.AsArray();
                lock (events) events.AddRange(batch.Select(e => e!.AsObject()));
            }
            Interlocked.Increment(ref requests);
            context.Response.StatusCode = 200;
            context.Response.Close();
        }
    }
}
