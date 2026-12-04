#pragma warning disable xUnit1051 // The helpers take their own optional token; cancellation is the subject of some tests.
using System.ClientModel.Primitives;
using System.Reflection;
using OpenAI;
using Xunit;
using static RudderStack.AI.OpenAI.Tests.Wire;

namespace RudderStack.AI.OpenAI.Tests;

// Review fixes of the OpenAI policy: locks, retained hooks and the minor findings.
public sealed class OpenAIFixRoundTests : IDisposable
{
    private const string ErrorChunk = """{"error":{"message":"overloaded","type":"server_error","code":"server_error"}}""";

    private readonly Rig rig = new();

    public void Dispose() => rig.Dispose();

    private static int HookCount(Interaction interaction) =>
        ((List<Action>)typeof(Interaction).GetField("beforeEnd", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(interaction)!).Count;

    private static async Task Drain(OpenAIClientOptions options, string body)
    {
        using var response = (await OpenAICallOps.SendPipelineAsync(options, "chat/completions", Body(body), new RequestOptions { BufferResponse = false })).GetRawResponse();
        using var reader = new StreamReader(response.ContentStream!);
        await reader.ReadToEndAsync();
    }

    [Fact]
    public async Task OpenAIStream_ErrorEvent_RunsAppCodeOutsideTheObserverLock()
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
        var call = new TrackedCall
        {
            Interaction = interaction,
            Ephemeral = false,
            Provider = "openai",
            Options = new RudderStackOpenAIOptions(),
            IsChat = true,
            Streamed = true,
            WantsContent = true,
            WantsText = true,
        };
        var observer = new ChatStreamObserver(call, default, injected: false);
        observer.OnEvent(null, Chunk("Hel"));

        // The error event reports the call; the app's redact hook blocks inside that report.
        var failing = Task.Run(() => observer.OnEvent(null, ErrorChunk));
        Assert.True(entered.Wait(TimeSpan.FromSeconds(10)), "the redact hook never ran");
        // Another thread reaching the observer (the interaction ending) must not wait for the app's hook.
        var other = Task.Run(() => observer.Finish(StreamEnd.Cancelled, null));
        var first = await Task.WhenAny(other, Task.Delay(TimeSpan.FromSeconds(5)));
        release.Set();
        await failing;
        Assert.Same(other, first);
        interaction.End();
    }

    [Fact]
    public async Task OpenAIStream_Finished_NoHookLeftOnTheInteraction()
    {
        rig.Script("openai.chat", ChatStream());
        Interaction? seen = null;
        await RudderStackAI.RunInteractionAsync(new() { UserId = "u" }, async interaction =>
        {
            seen = interaction;
            var before = HookCount(interaction);
            await Drain(rig.Options(), StreamRequest);
            Assert.Equal(before, HookCount(interaction));
        });
        Assert.NotNull(seen);
    }

    [Fact]
    public async Task OpenAIStream_BodyReadWhileOpen_HoldsOneHook()
    {
        rig.Script("openai.chat", ChatStream(hangAfter: true));
        await RudderStackAI.RunInteractionAsync(new() { UserId = "u" }, async interaction =>
        {
            var before = HookCount(interaction);
            using var response = (await OpenAICallOps.SendPipelineAsync(rig.Options(), "chat/completions", Body(StreamRequest), new RequestOptions { BufferResponse = false })).GetRawResponse();
            Assert.Equal(before + 1, HookCount(interaction));
        });
    }

    [Fact]
    public async Task OnBeforeEnd_Remover_TakesTheHookOut()
    {
        var ran = 0;
        await RudderStackAI.RunInteractionAsync(new() { UserId = "u" }, interaction =>
        {
            var remove = interaction.OnBeforeEnd(() => ran++);
            interaction.OnBeforeEnd(() => ran += 10);
            remove();
            remove();
            return Task.CompletedTask;
        });
        Assert.Equal(10, ran);
    }

    [Fact]
    public async Task SseTeeStream_ReadCancelledWithAnotherToken_EndsCancelled()
    {
        var observer = new Ending();
        // The request's own token is never cancelled; the app cancels the enumeration with its own.
        await using var tee = new SseTeeStream(new Waiting(), observer, filtering: false, CancellationToken.None);
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await tee.ReadExactlyAsync(new byte[16], cts.Token));
        Assert.Equal((StreamEnd.Cancelled, null), observer.End);
    }

    private sealed class Ending : ISseObserver
    {
        internal (StreamEnd, string?)? End { get; private set; }

        public bool Complete => false;

        public bool OnEvent(string? name, string data) => false;

        public void Finish(StreamEnd end, string? errorType) => End = (end, errorType);
    }

    // A source that waits for the read's token.
    private sealed class Waiting : Stream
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

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await Task.Delay(Timeout.Infinite, cancellationToken);
            return 0;
        }

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    [Fact]
    public async Task OpenAI_ErrorBodyUnreadable_RecordsFailureAndRethrows()
    {
        // The status says 500, then the body fails to arrive.
        using var cts = new CancellationTokenSource();
        rig.Script("openai.chat", J("""{"status":500,"hang_after":true,"sse":[{"data":"x"}]}"""));
        var task = RudderStackAI.RunInteractionAsync(new() { UserId = "u" }, async _ =>
        {
            var options = rig.Options(retry: new ClientRetryPolicy(0));
            await OpenAICallOps.SendPipelineAsync(options, "chat/completions", Body(Request), new RequestOptions { CancellationToken = cts.Token });
        });
        cts.CancelAfter(TimeSpan.FromMilliseconds(300));
        await Assert.ThrowsAnyAsync<Exception>(() => task);
        var p = await rig.ResponseAsync();
        Assert.Equal(1, (long)p["llm_call_count"]!);
        Assert.Equal("cancelled", (string?)p["error_type"]);
    }

    [Fact]
    public async Task OpenAI_QueuedResponsesBody_StillEndsTheEphemeralInteraction()
    {
        rig.Script("openai.responses", Reply("""{"id":"resp_1","object":"response","status":"queued","model":"gpt-4.1-mini","output":[]}"""));
        await OpenAICallOps.SendPipelineAsync(rig.Options(), "responses", Body("""{"model":"gpt-4.1-mini","input":"hi"}"""), new RequestOptions());
        await RudderStackAI.FlushAsync();
        // The ephemeral interaction ended: its answer event went out (with no call recorded for the queued body).
        Assert.Single(rig.Recorder.Named("ai_response_received"));
    }

    [Fact]
    public async Task OpenAI_StreamUsageFalse_StaysUnpriced()
    {
        rig.Script("openai.chat", Sse([Chunk("hi", "stop"), "[DONE]"]));
        var options = rig.Options(new RudderStackOpenAIOptions(StreamUsage: false));
        await RudderStackAI.RunInteractionAsync(new() { UserId = "u" }, async _ => await Drain(options, StreamRequest));
        var p = await rig.ResponseAsync();
        Assert.Null(p["total_cost_usd"]);
    }

    [Fact]
    public async Task OpenAI_ClassifierThroughPolicy_SeesTheRequestMessages()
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
        rig2.Script("openai.chat", Reply(ChatBody("It shipped.")));
        const string body = """{"model":"gpt-4.1-mini","messages":[{"role":"user","content":"first question"},{"role":"assistant","content":"first answer"},{"role":"user","content":"where is my order"}]}""";
        await RudderStackAI.RunInteractionAsync(new() { UserId = "u" }, async _ =>
            await OpenAICallOps.SendPipelineAsync(rig2.Options(), "chat/completions", Body(body), new RequestOptions()));
        await RudderStackAI.FlushAsync();

        var turn = Assert.Single(turns);
        Assert.Contains(turn.History, m => m.Content.Contains("first question", StringComparison.Ordinal));
    }

    [Fact]
    public async Task SseTeeStream_LongLine_DeliveredIntact()
    {
        var big = new string('x', 300_000);
        rig.Script("openai.chat", Sse([Chunk(big, "stop"), UsageChunk, "[DONE]"]));
        var text = "";
        await RudderStackAI.RunInteractionAsync(new() { UserId = "u" }, async _ =>
        {
            using var response = (await OpenAICallOps.SendPipelineAsync(rig.Options(), "chat/completions", Body(StreamRequest), new RequestOptions { BufferResponse = false })).GetRawResponse();
            text = await new StreamReader(response.ContentStream!).ReadToEndAsync();
        });
        Assert.Contains(big, text, StringComparison.Ordinal);
        var p = await rig.ResponseAsync();
        Assert.Equal("success", (string?)p["response_status"]);
    }

    private static ChatStreamObserver NewObserver(Interaction interaction) =>
        new(new TrackedCall { Interaction = interaction, Ephemeral = false, Provider = "openai", Options = new RudderStackOpenAIOptions(), IsChat = true, Streamed = true }, default, injected: false);

    [Fact]
    public async Task OpenAIStream_EndBeforeRemoveHookIsSet_StillRecordsTheCall()
    {
        var interaction = RudderStackAI.StartInteraction(new() { UserId = "u" });
        var observer = NewObserver(interaction);
        // The window of the constructor: the hook is live but its remover is not stored yet.
        typeof(StreamObserver).GetField("removeHook", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(observer, null);
        observer.OnEvent(null, Chunk("Hi"));
        interaction.End();
        await RudderStackAI.FlushAsync();
        var p = await rig.ResponseAsync();
        Assert.Equal("cancelled", (string?)p["error_type"]);
    }

    [Fact]
    public async Task OpenAIStream_ErrorHandledBeforeConcurrentEnd_RecordsTheErrorType()
    {
        var interaction = RudderStackAI.StartInteraction(new() { UserId = "u" });
        var observer = NewObserver(interaction);
        // The error event is noted; an end reaching Finish before the error's own Finish must not turn it into a cancel.
        typeof(StreamObserver).GetField("pendingError", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(observer, "server_error");
        interaction.End();
        await RudderStackAI.FlushAsync();
        var p = await rig.ResponseAsync();
        Assert.Equal("server_error", (string?)p["error_type"]);
    }
}
