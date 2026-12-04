using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace RudderStack.AI.TestKit;

/// <summary>One request the mock LLM received.</summary>
/// <param name="Method">The HTTP method.</param>
/// <param name="Path">The request path and query.</param>
/// <param name="Body">The request body (empty when none).</param>
public sealed record RecordedRequest(string Method, string Path, string Body);

/// <summary>
/// Stands in for the OpenAI, Anthropic and Google Gen AI HTTP APIs (FIXTURE-FORMAT.md, "`replies`"): each request on a
/// route takes the next scripted reply and nothing is made up. Point a provider client's transport at it.
/// </summary>
public sealed class MockLlmHandler : HttpMessageHandler
{
    private static readonly string[] Routes = ["openai.chat", "openai.responses", "anthropic.messages", "google.generate", "google.stream"];
    private static readonly JsonSerializerOptions Compact = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    private readonly Dictionary<string, Queue<JsonElement>> queues = new(StringComparer.Ordinal);
    private readonly List<RecordedRequest> requests = [];
    // Cancelled on dispose, so hanging requests and streams end with the case.
    private readonly CancellationTokenSource closed = new();

    /// <summary>Every request received so far, in order.</summary>
    public IReadOnlyList<RecordedRequest> Requests
    {
        get
        {
            lock (requests) return [.. requests];
        }
    }

    /// <summary>
    /// Queues fixture replies on <paramref name="route"/> (<c>openai.chat</c>, <c>openai.responses</c>,
    /// <c>anthropic.messages</c>, <c>google.generate</c>, <c>google.stream</c>), served in order, one per request.
    /// </summary>
    public void Script(string route, params JsonElement[] replies)
    {
        ArgumentNullException.ThrowIfNull(replies);
        if (!Routes.Contains(route)) throw new ArgumentException($"unknown route {route}", nameof(route));
        lock (queues)
        {
            if (!queues.TryGetValue(route, out var queue)) queues[route] = queue = new Queue<JsonElement>();
            foreach (var reply in replies) queue.Enqueue(reply.Clone());
        }
    }

    /// <inheritdoc />
    protected override HttpResponseMessage Send(HttpRequestMessage request, CancellationToken cancellationToken) =>
        SendAsync(request, cancellationToken).GetAwaiter().GetResult();

    /// <inheritdoc />
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        var uri = request.RequestUri ?? throw new ArgumentException("request has no URI", nameof(request));
        lock (requests) requests.Add(new RecordedRequest(request.Method.Method, uri.PathAndQuery, body));

        var route = request.Method == HttpMethod.Post ? RouteOf(uri.AbsolutePath) : null;
        if (route is null) return Error(HttpStatusCode.NotFound, $"testkit: no route for {request.Method} {uri.AbsolutePath}");
        JsonElement reply;
        lock (queues)
        {
            if (!queues.TryGetValue(route, out var queue) || !queue.TryDequeue(out reply))
            {
                return Error(HttpStatusCode.InternalServerError, $"testkit: no reply scripted for route {route}");
            }
        }
        return await ServeAsync(reply, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    protected override void Dispose(bool disposing)
    {
        if (disposing && !closed.IsCancellationRequested)
        {
            closed.Cancel();
            closed.Dispose();
        }
        base.Dispose(disposing);
    }

    private static string? RouteOf(string path) => path switch
    {
        _ when path.EndsWith("/chat/completions", StringComparison.Ordinal) => "openai.chat",
        _ when path.EndsWith("/responses", StringComparison.Ordinal) => "openai.responses",
        _ when path.EndsWith("/messages", StringComparison.Ordinal) => "anthropic.messages",
        _ when path.EndsWith(":generateContent", StringComparison.Ordinal) => "google.generate",
        _ when path.EndsWith(":streamGenerateContent", StringComparison.Ordinal) => "google.stream",
        _ => null,
    };

    private async Task<HttpResponseMessage> ServeAsync(JsonElement reply, CancellationToken cancellationToken)
    {
        if (reply.TryGetProperty("hang", out var hang) && hang.ValueKind == JsonValueKind.True)
        {
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, closed.Token);
            await Task.Delay(Timeout.Infinite, stop.Token).ConfigureAwait(false);
        }

        HttpContent content;
        if (reply.TryGetProperty("sse", out var sse))
        {
            var bytes = Encoding.UTF8.GetBytes(SseBody(sse));
            content = reply.TryGetProperty("hang_after", out var hangAfter) && hangAfter.ValueKind == JsonValueKind.True
                ? new StreamContent(new HangingStream(bytes, closed.Token))
                : new ByteArrayContent(bytes);
            content.Headers.ContentType = new MediaTypeHeaderValue("text/event-stream");
        }
        else if (reply.TryGetProperty("json", out var json))
        {
            content = new StringContent(JsonSerializer.Serialize(json, Compact), Encoding.UTF8, "application/json");
        }
        else
        {
            throw new InvalidOperationException("testkit: a reply needs json, sse or hang: " + reply.GetRawText());
        }

        var status = reply.TryGetProperty("status", out var s) ? (HttpStatusCode)s.GetInt32() : HttpStatusCode.OK;
        var response = new HttpResponseMessage(status) { Content = content };
        if (reply.TryGetProperty("headers", out var headers))
        {
            foreach (var header in headers.EnumerateObject())
            {
                var value = header.Value.GetString() ?? "";
                if (!response.Headers.TryAddWithoutValidation(header.Name, value))
                {
                    content.Headers.Remove(header.Name);
                    content.Headers.TryAddWithoutValidation(header.Name, value);
                }
            }
        }
        // As both reference mocks do; the fixture's own headers win.
        if (status is HttpStatusCode.TooManyRequests or (HttpStatusCode)529 && !response.Headers.Contains("retry-after"))
        {
            response.Headers.TryAddWithoutValidation("retry-after", "1");
        }
        return response;
    }

    // Each entry becomes `event: <event>\ndata: <data>\n\n`, data compact JSON unless it is a string ("[DONE]").
    private static string SseBody(JsonElement events)
    {
        var body = new StringBuilder();
        foreach (var e in events.EnumerateArray())
        {
            if (e.TryGetProperty("event", out var name) && name.ValueKind == JsonValueKind.String)
            {
                body.Append("event: ").Append(name.GetString()).Append('\n');
            }
            var data = e.TryGetProperty("data", out var d) ? d : default;
            body.Append("data: ")
                .Append(data.ValueKind switch
                {
                    JsonValueKind.String => data.GetString(),
                    JsonValueKind.Undefined => "null",
                    _ => JsonSerializer.Serialize(data, Compact),
                })
                .Append("\n\n");
        }
        return body.ToString();
    }

    private static HttpResponseMessage Error(HttpStatusCode status, string message) => new(status)
    {
        Content = new StringContent(
            JsonSerializer.Serialize(new { error = new { type = "testkit_error", message } }), Encoding.UTF8, "application/json"),
    };

    // Serves its bytes, then blocks every read until the reader cancels, the stream is disposed or the mock closes.
    private sealed class HangingStream(byte[] prefix, CancellationToken closed) : Stream
    {
        private readonly CancellationTokenSource disposed = new();
        private int position;

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override int Read(byte[] buffer, int offset, int count) =>
            ReadAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (position < prefix.Length)
            {
                var count = Math.Min(buffer.Length, prefix.Length - position);
                prefix.AsMemory(position, count).CopyTo(buffer);
                position += count;
                return count;
            }
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, closed, disposed.Token);
            await Task.Delay(Timeout.Infinite, stop.Token).ConfigureAwait(false);
            return 0;
        }

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing && !disposed.IsCancellationRequested)
            {
                disposed.Cancel();
                disposed.Dispose();
            }
            base.Dispose(disposing);
        }
    }
}
