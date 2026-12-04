#pragma warning disable xUnit1051 // The streams under test take their own tokens.
using System.ClientModel.Primitives;
using System.Net.ServerSentEvents;
using System.Text;
using System.Text.Json;
using OpenAI;
using RudderStack.AI.TestKit;
using Xunit;
using static RudderStack.AI.OpenAI.Tests.Wire;

namespace RudderStack.AI.OpenAI.Tests;

public sealed class OpenAIStreamTests : IDisposable
{
    private readonly Rig rig = new();

    public void Dispose() => rig.Dispose();

    // The SSE bodies of the recorded OpenAI-route streams (CASSETTE-FORMAT.md): the property tests' seeds.
    public static TheoryData<string> Recordings()
    {
        var data = new TheoryData<string>();
        foreach (var file in Directory.GetFiles(Path.Combine(SpecPaths.Spec, "fixtures", "cassettes", "examples"), "*.json").Order(StringComparer.Ordinal))
        {
            if (Streams(file).Count > 0) data.Add(Path.GetFileName(file));
        }
        return data;
    }

    internal static List<byte[]> Streams(string file)
    {
        using var document = JsonDocument.Parse(File.ReadAllText(file));
        var streams = new List<byte[]>();
        foreach (var i in document.RootElement.GetProperty("interactions").EnumerateArray())
        {
            var path = i.GetProperty("request").GetProperty("path").GetString()!;
            if (!path.EndsWith("/chat/completions", StringComparison.Ordinal) && !path.EndsWith("/responses", StringComparison.Ordinal)) continue;
            if (!i.GetProperty("response").TryGetProperty("events", out var events)) continue;
            var text = new StringBuilder();
            foreach (var e in events.EnumerateArray())
            {
                if (e.TryGetProperty("event", out var name)) text.Append("event: ").Append(name.GetString()).Append('\n');
                var payload = e.GetProperty("payload");
                text.Append("data: ").Append(payload.ValueKind == JsonValueKind.String ? payload.GetString() : payload.GetRawText()).Append("\n\n");
            }
            streams.Add(Encoding.UTF8.GetBytes(text.ToString()));
        }
        return streams;
    }

    [Fact]
    public void Recordings_AreFound()
    {
        Assert.Single(Streams(Path.Combine(SpecPaths.Spec, "fixtures", "cassettes", "examples", "node-openai.json")));
        Assert.True(Recordings().ToList().Count >= 5);
    }

    [Theory]
    [MemberData(nameof(Recordings))]
    public async Task SseTeeStream_AnyByteSplit_SameEvents(string name)
    {
        var random = new Random(7403);
        foreach (var bytes in Streams(Path.Combine(SpecPaths.Spec, "fixtures", "cassettes", "examples", name)))
        {
            var whole = new Recording();
            Assert.Equal(bytes, await Drain(new SseTeeStream(new MemoryStream(bytes), whole, false, default), 1 << 16));
            for (var run = 0; run < 25; run++)
            {
                var split = new Recording();
                var delivered = await Drain(new SseTeeStream(new Chunked(bytes, random), split, run % 2 == 0, default), random.Next(1, 200));
                Assert.Equal(whole.Events, split.Events);
                Assert.Equal(1, split.Finishes);
                if (run % 2 != 0) Assert.Equal(bytes, delivered);
            }
        }
    }

    [Fact]
    public async Task SseTeeStream_CutOrCorrupted_PassesThroughAndEndsOneAnswer()
    {
        var random = new Random(7403);
        var source = Streams(Path.Combine(SpecPaths.Spec, "fixtures", "cassettes", "examples", "node-openai.json")).Single();
        for (var run = 0; run < 30; run++)
        {
            var bytes = (byte[])source.Clone();
            if (run % 2 == 0) bytes = bytes[..random.Next(0, bytes.Length)];
            else for (var k = 0; k < 5; k++) bytes[random.Next(bytes.Length)] = (byte)random.Next(256);

            // As the app's client reads the stream alone.
            var alone = await ReadEvents(new MemoryStream(bytes));
            using var rig2 = new Rig();
            var options = Options(bytes, new RudderStackOpenAIOptions(StreamUsage: false));
            using var response = (await OpenAICallOps.SendPipelineAsync(options, "chat/completions", Body(StreamRequest), new RequestOptions { BufferResponse = false })).GetRawResponse();
            var tracked = await ReadEvents(response.ContentStream!);
            Assert.Equal(alone, tracked);
            response.Dispose();

            await RudderStackAI.FlushAsync();
            var answer = Assert.Single(rig2.Recorder.Named("ai_response_received"));
            Assert.Empty(SchemaValidator.Errors(rig2.Recorder.Tracks.Single(t => (string?)t["event"] == "ai_response_received")));
            Assert.Equal(1, (long)answer["llm_call_count"]!);
        }
    }

    [Theory]
    [InlineData("null")]
    [InlineData("-5")]
    [InlineData("1e30")]
    [InlineData("\"x\"")]
    [InlineData("12345678901234567890123")]
    [InlineData("1.5")]
    [InlineData("{\"a\":1}")]
    public async Task OpenAIUsage_ArbitraryValues_ResultUnchangedEventsValid(string value)
    {
        var body = """{"id":"c1","model":"gpt-4.1-mini","choices":[{"index":0,"message":{"role":"assistant","content":"hi"},"finish_reason":"stop"}],"usage":{"prompt_tokens":VALUE,"completion_tokens":VALUE,"completion_tokens_details":{"reasoning_tokens":VALUE},"prompt_tokens_details":{"cached_tokens":VALUE}}}""".Replace("VALUE", value, StringComparison.Ordinal);
        var streamed = Sse(["""{"id":"c1","model":"m","choices":[{"index":0,"delta":{"content":"hi"},"finish_reason":"stop"}],"usage":{"prompt_tokens":VALUE,"completion_tokens":VALUE}}""".Replace("VALUE", value, StringComparison.Ordinal), "[DONE]"]);
        rig.Script("openai.chat", Reply(body), streamed);
        var text = "";
        await RudderStackAI.RunInteractionAsync(new() { UserId = "u" }, async _ =>
        {
            using var response = (await OpenAICallOps.SendPipelineAsync(rig.Options(), "chat/completions", Body(Request), new RequestOptions())).GetRawResponse();
            text = response.Content.ToString();
            using var stream = (await OpenAICallOps.SendPipelineAsync(rig.Options(), "chat/completions", Body(StreamRequest), new RequestOptions { BufferResponse = false })).GetRawResponse();
            await new StreamReader(stream.ContentStream!).ReadToEndAsync();
        });

        using var sent = JsonDocument.Parse(text);
        using var expected = JsonDocument.Parse(body);
        Assert.Equal(expected.RootElement.GetRawText(), sent.RootElement.GetRawText());
        await RudderStackAI.FlushAsync();
        foreach (var track in rig.Recorder.Tracks) Assert.Empty(SchemaValidator.Errors(track));
        foreach (var p in rig.Recorder.Named("ai_response_received"))
        {
            Assert.True((long)p["total_input_tokens"]! >= 0);
            Assert.True((long)p["total_output_tokens"]! >= 0);
        }
    }

    [Fact]
    public async Task SseTeeStream_RecorderThrows_StreamStillDelivered()
    {
        var errors = new List<ErrorInfo>();
        RudderStackAI.Configure(o => o.OnError = (_, info) => errors.Add(info));
        var bytes = Streams(Path.Combine(SpecPaths.Spec, "fixtures", "cassettes", "examples", "node-openai.json")).Single();
        var observer = new Recording { Throw = true };

        var delivered = await Drain(new SseTeeStream(new MemoryStream(bytes), observer, true, default), 64);

        Assert.Equal(bytes, delivered);
        Assert.Equal(1, observer.Finishes);
        var error = Assert.Single(errors);
        Assert.Equal(ErrorKind.Internal, error.Kind);
    }

    private static OpenAIClientOptions Options(byte[] stream, RudderStackOpenAIOptions tracking)
    {
        var options = new OpenAIClientOptions
        {
            Endpoint = new Uri("http://mock.test/v1"),
            RetryPolicy = new ClientRetryPolicy(0),
            Transport = new HttpClientPipelineTransport(new HttpClient(new Raw(stream))),
        };
        return options.AddRudderStack(tracking);
    }

    private static async Task<List<string>> ReadEvents(Stream stream)
    {
        var events = new List<string>();
        try
        {
            await foreach (var item in SseParser.Create(stream).EnumerateAsync()) events.Add(item.Data);
        }
        catch (Exception ex)
        {
            events.Add("!" + ex.GetType().Name);
        }
        return events;
    }

    private static async Task<byte[]> Drain(Stream stream, int buffer)
    {
        using var output = new MemoryStream();
        await using (stream)
        {
            var bytes = new byte[buffer];
            int n;
            while ((n = await stream.ReadAsync(bytes)) > 0) output.Write(bytes, 0, n);
        }
        return output.ToArray();
    }

    private sealed class Raw(byte[] body) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var content = new ByteArrayContent(body);
            content.Headers.ContentType = new("text/event-stream");
            return Task.FromResult(new HttpResponseMessage { Content = content });
        }
    }

    // Serves its bytes in random-sized pieces.
    private sealed class Chunked(byte[] bytes, Random random) : Stream
    {
        private int position;

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => bytes.Length;

        public override long Position
        {
            get => position;
            set => throw new NotSupportedException();
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            var n = Math.Min(Math.Min(count, random.Next(1, 40)), bytes.Length - position);
            Array.Copy(bytes, position, buffer, offset, n);
            position += n;
            return n;
        }

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private sealed class Recording : ISseObserver
    {
        internal List<string> Events { get; } = [];

        internal int Finishes { get; private set; }

        internal bool Throw { get; init; }

        public bool Complete => false;

        public bool OnEvent(string? name, string data)
        {
            Events.Add($"{name}|{data}");
            return Throw ? throw new InvalidOperationException("recorder failed") : false;
        }

        public void Finish(StreamEnd end, string? errorType) => Finishes++;
    }
}
