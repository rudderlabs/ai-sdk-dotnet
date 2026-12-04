#pragma warning disable xUnit1051 // The helpers take their own optional token; cancellation is the subject of some tests.
using System.ClientModel;
using System.ClientModel.Primitives;
using System.Text;
using OpenAI;
using Xunit;
using static RudderStack.AI.OpenAI.Tests.Wire;

namespace RudderStack.AI.OpenAI.Tests;

// Edge cases in the OpenAI policy: SSE line endings, error events, tool inputs and body-read failures.
public sealed class OpenAIStreamEdgeCaseTests : IDisposable
{
    private readonly Rig rig = new();

    public void Dispose() => rig.Dispose();

    private static async Task Post(OpenAIClientOptions options, string route, string body) =>
        await OpenAICallOps.SendPipelineAsync(options, route, BinaryContent.Create(BinaryData.FromString(body)), new RequestOptions { BufferResponse = true });

    private static ResponsesStreamObserver NewResponses(Interaction interaction) =>
        new(new TrackedCall { Interaction = interaction, Ephemeral = false, Provider = "openai", Options = new RudderStackOpenAIOptions(), IsChat = false, Streamed = true, WantsContent = true, WantsText = true }, default);

    [Fact]
    public async Task OpenAIStream_EndWhileReportBlocked_WaitsForTheReport()
    {
        var entered = new ManualResetEventSlim();
        var release = new ManualResetEventSlim();
        using var rig2 = new Rig(o =>
        {
            o.CaptureContent = CaptureContentPolicy.FromBoolean(true);
            o.RedactHook = s =>
            {
                entered.Set();
                release.Wait(TimeSpan.FromSeconds(10));
                return s;
            };
        });
        var interaction = RudderStackAI.StartInteraction(new() { UserId = "u" });
        var call = new TrackedCall { Interaction = interaction, Ephemeral = false, Provider = "openai", Options = new RudderStackOpenAIOptions(), IsChat = true, Streamed = true, WantsContent = true, WantsText = true };
        var observer = new ChatStreamObserver(call, default, injected: false);
        observer.OnEvent(null, Chunk("Hel"));

        var finishing = Task.Run(() => observer.Finish(StreamEnd.Cancelled, null));
        Assert.True(entered.Wait(TimeSpan.FromSeconds(10)), "the redact hook never ran");
        // The end hook finds the observer finished: End must still wait for the report in flight.
        var ending = Task.Run(() => interaction.End());
        var first = await Task.WhenAny(ending, Task.Delay(TimeSpan.FromMilliseconds(700)));
        Assert.NotSame(ending, first);
        release.Set();
        await finishing;
        await ending;
        await RudderStackAI.FlushAsync();
        // The answer includes the call the blocked report recorded.
        Assert.Equal(1, (long)rig2.Recorder.Response()["llm_call_count"]!);
    }

    [Fact]
    public async Task OpenAI_ResponsesStringInput_ReachesTheClassifier()
    {
        var turns = new List<ClassifyTurn>();
        using var rig2 = new Rig(o => o.Classifier = new ClassifierOptions
        {
            Intents = ["order_status"],
            Classify = (turn, _) =>
            {
                lock (turns) turns.Add(turn);
                return Task.FromResult<ClassifyResult?>(new ClassifyResult { Intent = "order_status", Outcome = Outcomes.Resolved });
            },
        });
        rig2.Script("openai.responses", Reply("""{"id":"resp_1","object":"response","status":"completed","model":"gpt-4.1-mini","output":[{"type":"message","role":"assistant","content":[{"type":"output_text","text":"It shipped."}]}],"usage":{"input_tokens":3,"output_tokens":2}}"""));
        await RudderStackAI.RunInteractionAsync(new() { UserId = "u" }, async _ =>
            await OpenAICallOps.SendPipelineAsync(rig2.Options(), "responses", Body("""{"model":"gpt-4.1-mini","input":"where is my order"}"""), new RequestOptions()));
        await RudderStackAI.FlushAsync();

        var turn = Assert.Single(turns);
        Assert.Equal("where is my order", turn.Prompt);
    }

    [Fact]
    public async Task OpenAI_BodyUnreadable_RecordsFailureAndRethrows()
    {
        using var rig2 = new Rig();
        var options = new OpenAIClientOptions
        {
            Endpoint = new Uri("http://mock.test/v1"),
            RetryPolicy = new ClientRetryPolicy(0),
            Transport = new HttpClientPipelineTransport(new HttpClient(new Broken())),
        };
        options.AddRudderStack();
        var task = RudderStackAI.RunInteractionAsync(new() { UserId = "u" }, async _ =>
            await OpenAICallOps.SendPipelineAsync(options, "chat/completions", Body(Request), new RequestOptions { BufferResponse = false }));
        await Assert.ThrowsAnyAsync<Exception>(() => task);
        var p = await rig2.ResponseAsync();
        Assert.Equal(1, (long)p["llm_call_count"]!);
        Assert.NotNull(p["error_type"]);
    }

    private sealed class Broken : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage { Content = new StreamContent(new Failing()) });

        private sealed class Failing : Stream
        {
            public override bool CanRead => true;

            public override bool CanSeek => false;

            public override bool CanWrite => false;

            public override long Length => throw new NotSupportedException();

            public override long Position
            {
                get => throw new NotSupportedException();
                set => throw new NotSupportedException();
            }

            public override int Read(byte[] buffer, int offset, int count) => throw new IOException("connection reset");

            public override void Flush()
            {
            }

            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

            public override void SetLength(long value) => throw new NotSupportedException();

            public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        }
    }

    [Theory]
    [InlineData("\r")]
    [InlineData("\n")]
    [InlineData("\r\n")]
    public async Task SseTeeStream_EveryLineEnding_DeliveredIncrementally(string eol)
    {
        var text = $"data: one{eol}{eol}data: two{eol}{eol}";
        var observer = new Events();
        // The source never ends: events must be seen without waiting for EOF.
        await using var tee = new SseTeeStream(new Held(Encoding.UTF8.GetBytes(text)), observer, filtering: false, CancellationToken.None);
        var buffer = new byte[text.Length];
        await tee.ReadExactlyAsync(buffer).AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(text, Encoding.UTF8.GetString(buffer));
        // The second event is dispatched on the next read's scan, as the app asks for more.
        var more = tee.ReadAsync(new byte[1]).AsTask();
        await Task.Delay(100);
        Assert.Equal(["one", "two"], observer.Data);
        Assert.False(more.IsCompleted);
    }

    [Fact]
    public async Task SseTeeStream_CrlfSplitAcrossReads_IsOneLineEnding()
    {
        var observer = new Events();
        await using var tee = new SseTeeStream(new Pieces("data: a\r", "\n\r", "\ndata: b\r", "\n\r\n"), observer, filtering: false, CancellationToken.None);
        using var output = new MemoryStream();
        await tee.CopyToAsync(output);
        Assert.Equal("data: a\r\n\r\ndata: b\r\n\r\n", Encoding.UTF8.GetString(output.ToArray()));
        Assert.Equal(["a", "b"], observer.Data);
    }

    [Fact]
    public async Task OpenAIResponsesStream_FlatErrorEvent_ClassifiedByItsCode()
    {
        var interaction = RudderStackAI.StartInteraction(new() { UserId = "u" });
        var observer = NewResponses(interaction);
        observer.OnEvent(null, """{"type":"error","code":"insufficient_quota","message":"You exceeded your quota"}""");
        interaction.End();
        await RudderStackAI.FlushAsync();
        var p = await rig.ResponseAsync();
        Assert.Equal("rate_limit", (string?)p["error_type"]);
    }

    [Fact]
    public async Task OpenAIResponsesStream_ToolInputDeltas_SurviveACancel()
    {
        using var rig2 = new Rig(o => o.CaptureContent = CaptureContentPolicy.FromBoolean(true));
        var interaction = RudderStackAI.StartInteraction(new() { UserId = "u" });
        var observer = NewResponses(interaction);
        observer.OnEvent("response.output_item.added", """{"type":"response.output_item.added","item":{"type":"function_call","id":"fc_1","call_id":"call_1","name":"lookup","arguments":""}}""");
        observer.OnEvent("response.function_call_arguments.delta", """{"type":"response.function_call_arguments.delta","item_id":"fc_1","delta":"{\"city\":"}""");
        observer.OnEvent("response.function_call_arguments.delta", """{"type":"response.function_call_arguments.delta","item_id":"fc_1","delta":"\"Paris\"}"}""");
        interaction.End();
        await RudderStackAI.FlushAsync();
        Assert.Contains("Paris", string.Concat(rig2.Recorder.Tracks.Select(t => t.ToJsonString())), StringComparison.Ordinal);
    }

    [Fact]
    public async Task OpenAI_ToolOutputPastTheParseLimit_IsNotClassifiedAsFailed()
    {
        var padded = """{"successful":false}""".PadLeft(ErrorClassifier.ToolOutputParseLimit + 1);
        rig.Script(
            "openai.chat",
            Reply("""{"id":"c1","model":"gpt-4.1-mini","choices":[{"index":0,"message":{"role":"assistant","content":null,"tool_calls":[{"id":"call_1","type":"function","function":{"name":"lookup","arguments":"{}"}}]},"finish_reason":"tool_calls"}],"usage":{"prompt_tokens":10,"completion_tokens":5}}"""),
            Reply("""{"id":"c2","model":"gpt-4.1-mini","choices":[{"index":0,"message":{"role":"assistant","content":"done"},"finish_reason":"stop"}],"usage":{"prompt_tokens":1,"completion_tokens":1}}"""));
        await RudderStackAI.RunInteractionAsync(
            new() { UserId = "u", ToolBreakdown = true },
            async _ =>
            {
                await Post(rig.Options(), "chat/completions", """{"model":"m","messages":[{"role":"user","content":"hi"}]}""");
                var request = new System.Text.Json.Nodes.JsonObject
                {
                    ["model"] = "m",
                    ["messages"] = new System.Text.Json.Nodes.JsonArray(new System.Text.Json.Nodes.JsonObject { ["role"] = "tool", ["tool_call_id"] = "call_1", ["content"] = padded }),
                };
                await Post(rig.Options(), "chat/completions", request.ToJsonString());
            });

        var tool = (await rig.ResponseAsync())["tool_breakdown"]![0]!;
        Assert.Equal(0, (int)(tool["error_count"] ?? 0));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SseTeeStream_LeadingBom_FirstLineStillParsed(bool split)
    {
        var interaction = RudderStackAI.StartInteraction(new() { UserId = "u" });
        var observer = NewResponses(interaction);
        var bom = new byte[] { 0xEF, 0xBB, 0xBF };
        var body = Encoding.UTF8.GetBytes("""data: {"type":"response.completed","response":{"id":"r1","status":"completed","model":"gpt-4.1-mini","output":[],"usage":{"input_tokens":3,"output_tokens":2}}}""" + "\n\n");
        byte[][] pieces = split ? [bom[..1], [.. bom[1..], .. body]] : [[.. bom, .. body]];
        await using var tee = new SseTeeStream(new Pieces(pieces), observer, filtering: false, CancellationToken.None);
        using var output = new MemoryStream();
        await tee.CopyToAsync(output);
        Assert.Equal([.. bom, .. body], output.ToArray());

        interaction.End();
        await RudderStackAI.FlushAsync();
        var p = await rig.ResponseAsync();
        Assert.Equal(3, (long)p["total_input_tokens"]!);
        Assert.Null(p["error_type"]);
    }

    private sealed class Events : ISseObserver
    {
        internal List<string> Data { get; } = [];

        public bool Complete => false;

        public bool OnEvent(string? name, string data)
        {
            lock (Data) Data.Add(data);
            return false;
        }

        public void Finish(StreamEnd end, string? errorType)
        {
        }
    }

    // Serves its bytes once, then waits for the read's token.
    private sealed class Held(byte[] bytes) : Pieces2(bytes);

    private abstract class Pieces2 : Stream
    {
        private readonly Queue<byte[]> queue = new();

        protected Pieces2(params byte[][] pieces)
        {
            foreach (var piece in pieces) queue.Enqueue(piece);
        }

        protected bool HangAtEnd { get; init; } = true;

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (queue.Count == 0)
            {
                if (HangAtEnd) await Task.Delay(Timeout.Infinite, cancellationToken);
                return 0;
            }
            var piece = queue.Dequeue();
            piece.CopyTo(buffer);
            return piece.Length;
        }

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    // Serves each piece as one read, then ends.
    private sealed class Pieces : Pieces2
    {
        internal Pieces(params string[] pieces)
            : base([.. pieces.Select(Encoding.UTF8.GetBytes)]) => HangAtEnd = false;

        internal Pieces(params byte[][] pieces)
            : base(pieces) => HangAtEnd = false;
    }
}
