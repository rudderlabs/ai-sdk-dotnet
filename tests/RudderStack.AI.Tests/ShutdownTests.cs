using RudderStack.AI.Testing;
using Xunit;

namespace RudderStack.AI.Tests;

public sealed class ShutdownTests : IDisposable
{
    public ShutdownTests()
    {
        RudderStackAI.ResetForTests();
        Warnings.Sink = _ => { };
    }

    public void Dispose() => RudderStackAI.ResetForTests();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static Interaction Open(string user, Recorder? to = null)
    {
        var interaction = RudderStackAI.StartInteraction(new() { UserId = user, Analytics = to });
        interaction.RecordCall(new LlmCall { Provider = "openai", Model = "gpt-4.1-mini", InputTokens = 3, OutputTokens = 2 });
        return interaction;
    }

    [Fact]
    public async Task Shutdown_EndsOpenInteractionsIncomplete()
    {
        var client = new TestClient();
        Captured.Configure(o => o.Analytics = client);
        var recorder = new Recorder();
        var a = Open("a", recorder);
        var b = Open("b", recorder);

        Assert.True(await RudderStackAI.ShutdownAsync(ct: Ct));

        var responses = recorder.Named("ai_response_received");
        Assert.Equal(2, responses.Count);
        Assert.All(responses, p =>
        {
            Assert.Equal("incomplete", (string?)p["response_status"]);
            Assert.Equal("shutdown", (string?)p["end_reason"]);
            Assert.Null(p["error_type"]);
            Assert.Equal(1, (long)p["llm_call_count"]!);
        });
        Assert.Equal(new[] { a.Id, b.Id }.Order(), responses.Select(p => (string)p["interaction_id"]!).Order());
        // The interaction's own end afterwards sends nothing more, and the client stays open.
        a.End();
        b.End();
        Assert.Equal(2, recorder.Named("ai_response_received").Count);
        Assert.Equal(0, client.Disposals);
    }

    [Fact]
    public async Task Shutdown_LeavesPausedInteractionsAlone()
    {
        var recorder = Captured.Configure();
        var paused = Open("p");
        var open = Open("o");
        Assert.NotNull(paused.Pause());

        await RudderStackAI.ShutdownAsync(ct: Ct);

        var statuses = recorder.Named("ai_response_received").ToDictionary(p => (string)p["interaction_id"]!, p => (string?)p["response_status"]);
        Assert.Equal("paused", statuses[paused.Id]);
        Assert.Equal("incomplete", statuses[open.Id]);
        Assert.Equal(2, statuses.Count);
        Assert.True(paused.IsPaused);
        paused.End();
        Assert.Equal(3, recorder.Named("ai_response_received").Count);
    }

    [Fact]
    public async Task ShutdownAsync_CalledTwice_Safe()
    {
        var client = new TestClient();
        Captured.Configure(o => o.Analytics = client);
        var recorder = new Recorder();
        Open("a", recorder);

        Assert.True(await RudderStackAI.ShutdownAsync(ct: Ct));
        Assert.True(await RudderStackAI.ShutdownAsync(ct: Ct));

        Assert.Single(recorder.Named("ai_response_received"));
        Assert.Equal(0, client.Disposals);
        // The client is still usable afterwards.
        var late = RudderStackAI.StartInteraction(new() { UserId = "late", Analytics = recorder });
        late.End();
        Assert.Equal(2, recorder.Named("ai_response_received").Count);
    }

    [Fact]
    public async Task ShutdownAsync_TokenCancelled_ReturnsFalse()
    {
        Captured.Configure();
        var open = Open("a");
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        Assert.False(await RudderStackAI.ShutdownAsync(ct: cts.Token));

        Assert.True(open.Ended);
    }

    [Fact]
    public async Task ShutdownAsync_StopsQueueingClassifications()
    {
        var calls = 0;
        var recorder = Captured.Configure(o => o.Classifier = new ClassifierOptions
        {
            Classify = (_, _) =>
            {
                Interlocked.Increment(ref calls);
                return Task.FromResult<ClassifyResult?>(new ClassifyResult { Intent = "order_status", Outcome = Outcomes.Resolved });
            },
        });

        await RudderStackAI.ShutdownAsync(ct: Ct);
        Assert.True(BackgroundRunner.ShuttingDown);
        var interaction = RudderStackAI.StartInteraction(new() { UserId = "u", PromptText = "hi" });
        interaction.RecordCall(new LlmCall { Provider = "openai", Model = "m", InputTokens = 1, OutputText = "hello" });
        interaction.End();
        await RudderStackAI.FlushAsync(ct: Ct);

        Assert.Equal(0, calls);
        Assert.Empty(recorder.Named("ai_interaction_classified"));
        Assert.Single(recorder.Named("ai_response_received"));
    }

    [Fact]
    public async Task Shutdown_PauseRegisteredBeforeSelection_PausesInsteadOfEnding()
    {
        var recorder = Captured.Configure();
        var interaction = Open("a");
        interaction.OnBeforeEnd(() => interaction.Pause());

        await RudderStackAI.ShutdownAsync(ct: Ct);

        var p = Assert.Single(recorder.Named("ai_response_received"));
        Assert.Equal("paused", (string?)p["response_status"]);
        Assert.True(interaction.IsPaused);
    }
}
