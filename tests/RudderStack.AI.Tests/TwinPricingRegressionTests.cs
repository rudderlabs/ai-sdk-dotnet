using Xunit;

namespace RudderStack.AI.Tests;

public sealed class TwinPricingRegressionTests : IDisposable
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5);
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public TwinPricingRegressionTests() => RudderStackAI.ResetForTests();

    public void Dispose() => RudderStackAI.ResetForTests();

    [Fact]
    public async Task PauseWaitsForTwinCapture()
    {
        using var capture = new Block();
        var recorder = Captured.Configure(options =>
        {
            options.EmitLlmCalls = true;
            options.CaptureContent = CaptureContentPolicy.All;
            options.Credits = input => input.InputTokens;
            options.RedactHook = text =>
            {
                if (text == "wrapper output") capture.Wait();
                return text;
            };
        });
        var interaction = RudderStackAI.StartInteraction(new() { UserId = "u" });
        var span = new LlmCall { Model = "m", ResponseId = "twin", Integration = "tracing", InputTokens = 10 };
        interaction.RecordCall(span);
        var wrapper = Task.Run(() => interaction.RecordCall(span with { Integration = "openai", InputTokens = 100, OutputText = "wrapper output" }), Ct);
        await capture.Entered.Task.WaitAsync(Timeout, Ct);
        var pause = Task.Run(() => interaction.Pause(), Ct);
        try
        {
            await Task.Delay(50, Ct);
            Assert.False(pause.IsCompleted);
        }
        finally
        {
            capture.Release.Set();
            Assert.True(await wrapper.WaitAsync(Timeout, Ct));
            Assert.NotNull(await pause.WaitAsync(Timeout, Ct));
        }
        Assert.Equal(100, (long?)recorder.Response()["total_input_tokens"]);
        Assert.Equal(100, (double?)recorder.Response()["total_credits"]);
    }

    [Fact]
    public async Task SingletonPricingStartedDuringPauseBelongsToTheResumedSegment()
    {
        using var beforeEnd = new Block();
        using var pricing = new Block();
        var recorder = Captured.Configure(options => options.Credits = input =>
        {
            pricing.Wait();
            return input.InputTokens;
        });
        var interaction = RudderStackAI.StartInteraction(new() { UserId = "u" });
        interaction.OnBeforeEnd(beforeEnd.Wait);
        var pause = Task.Run(() => interaction.Pause(), Ct);
        await beforeEnd.Entered.Task.WaitAsync(Timeout, Ct);
        var report = Task.Run(() => interaction.RecordCall(new() { Model = "m", InputTokens = 10 }), Ct);
        try
        {
            await pricing.Entered.Task.WaitAsync(Timeout, Ct);
            beforeEnd.Release.Set();
            Assert.NotNull(await pause.WaitAsync(Timeout, Ct));
            Assert.Equal(0, (long?)recorder.Response()["llm_call_count"]);
        }
        finally
        {
            beforeEnd.Release.Set();
            pricing.Release.Set();
            Assert.True(await report.WaitAsync(Timeout, Ct));
        }
        interaction.End();
        var resumed = recorder.Named("ai_response_received")[1];
        Assert.Equal(10, (double?)resumed["total_credits"]);
        Assert.Equal(1, (long?)resumed["llm_call_count"]);
    }

    [Fact]
    public async Task EndWaitsForUnrelatedStreamUsageWhilePricingIsBlocked()
    {
        using var pricing = new Block();
        using var stream = new Block();
        var recorder = Captured.Configure(options => options.Credits = input =>
        {
            pricing.Wait();
            return input.InputTokens;
        });
        var interaction = RudderStackAI.StartInteraction(new() { UserId = "u" });
        var first = Task.Run(() => interaction.RecordCall(new() { Model = "A", InputTokens = 10 }), Ct);
        await pricing.Entered.Task.WaitAsync(Timeout, Ct);
        var second = Task.Run(() =>
        {
            using var report = interaction.BeginReport();
            stream.Wait();
            return interaction.RecordCall(new() { Model = "B", InputTokens = 50, Credits = 0 });
        }, Ct);
        await stream.Entered.Task.WaitAsync(Timeout, Ct);
        var end = Task.Run(() => interaction.End(), Ct);
        try
        {
            await Task.Delay(50, Ct);
            Assert.False(end.IsCompleted);
            stream.Release.Set();
            Assert.True(await second.WaitAsync(Timeout, Ct));
            await end.WaitAsync(Timeout, Ct);
            Assert.Equal(50, (long?)recorder.Response()["total_input_tokens"]);
            Assert.Equal(0, (double?)recorder.Response()["total_credits"]);
        }
        finally
        {
            stream.Release.Set();
            pricing.Release.Set();
            Assert.False(await first.WaitAsync(Timeout, Ct));
        }
    }

    [Theory]
    [InlineData("priority", "fast")]
    [InlineData(null, null)]
    public void TwinWithoutCreditsHookUsesTheTierOfTheRetainedUsage(string? wrapperTier, string? expectedTier)
    {
        var recorder = Captured.Configure(options => options.EmitLlmCalls = true);
        var interaction = RudderStackAI.StartInteraction(new() { UserId = "u" });
        var now = RudderStackAI.Clock.GetUtcNow();
        var span = new LlmCall { Provider = "openai", Model = "m", ResponseId = "twin", Integration = "tracing", ServiceTier = "flex", StartedAt = now };
        interaction.RecordCall(span);
        interaction.RecordCall(span with { Integration = "openai", ServiceTier = wrapperTier, InputTokens = 100 });
        interaction.End();
        Assert.Equal(expectedTier, (string?)Assert.Single(recorder.Named("ai_llm_response_received"))["service_tier"]);
        Assert.Equal(expectedTier, (string?)recorder.Response()["usage_breakdown"]![0]!["service_tier"]);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    [InlineData(false, true)]
    public void TwinCreditsHookUsesTheTierOfTheRetainedUsage(bool spanFirst, bool reentrant)
    {
        var now = RudderStackAI.Clock.GetUtcNow();
        var span = new LlmCall { Provider = "openai", Model = "m", ResponseId = "twin", Integration = "tracing", ServiceTier = "priority", InputTokens = 10, StartedAt = now, EndedAt = now };
        var wrapper = span with { Integration = "openai", ServiceTier = "default", InputTokens = 100 };
        var first = spanFirst ? span : wrapper;
        var second = spanFirst ? wrapper : span;
        var priced = new List<(long InputTokens, string? Tier)>();
        Interaction interaction = null!;
        var recorder = Captured.Configure(options =>
        {
            options.EmitLlmCalls = true;
            options.Credits = input =>
            {
                priced.Add((input.InputTokens, input.ServiceTier));
                if (reentrant && priced.Count == 1) interaction.RecordCall(second);
                return input.InputTokens * (input.ServiceTier == "fast" ? 2 : 1);
            };
        });
        interaction = RudderStackAI.StartInteraction(new() { UserId = "u" });
        interaction.RecordCall(first);
        if (!reentrant) interaction.RecordCall(second);
        interaction.End();

        Assert.Equal([(first.InputTokens, spanFirst ? "fast" : "standard"), (100L, "standard")], priced);
        var response = recorder.Response();
        Assert.Equal(100, (double?)response["total_credits"]);
        var call = Assert.Single(recorder.Named("ai_llm_response_received"));
        Assert.Equal(100, (double?)call["credits"]);
        Assert.Equal("standard", (string?)call["service_tier"]);
        Assert.Equal("standard", (string?)Assert.Single(response["usage_breakdown"]!.AsArray())!["service_tier"]);
    }

    [Fact]
    public async Task ClassifierAndPrimaryModelFollowAdmissionOrder()
    {
        using var pricing = new Block();
        var answer = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var recorder = Captured.Configure(options =>
        {
            options.Credits = input =>
            {
                if (input.Model == "A") pricing.Wait();
                return input.InputTokens;
            };
            options.Classifier = new ClassifierOptions
            {
                Classify = (turn, _) =>
                {
                    answer.TrySetResult(turn.Answer);
                    return Task.FromResult<ClassifyResult?>(null);
                },
                Intents = ["test"],
            };
        });
        var interaction = RudderStackAI.StartInteraction(new() { UserId = "u", Classify = true });
        var first = Task.Run(() => interaction.RecordCall(new() { Model = "A", OutputText = "A" }), Ct);
        try
        {
            await pricing.Entered.Task.WaitAsync(Timeout, Ct);
            Assert.True(interaction.RecordCall(new() { Model = "B", OutputText = "B" }));
        }
        finally
        {
            pricing.Release.Set();
            Assert.True(await first.WaitAsync(Timeout, Ct));
        }
        interaction.End();
        Assert.Equal("A", (string?)recorder.Response()["primary_model"]);
        Assert.Equal("A", await answer.Task.WaitAsync(Timeout, Ct));
        Assert.True(await RudderStackAI.FlushAsync(Timeout, Ct));
    }

    [Fact]
    public void TimedCancelledWrapperEmitsImmediatelyWithCreditsConfigured()
    {
        var hookCalls = 0;
        var recorder = Captured.Configure(options =>
        {
            options.EmitLlmCalls = true;
            options.Credits = _ => ++hookCalls;
        });
        var interaction = RudderStackAI.StartInteraction(new() { UserId = "u" });
        interaction.RecordCall(new() { Model = "m", Integration = "openai", ErrorType = "cancelled", StartedAt = RudderStackAI.Clock.GetUtcNow() });
        Assert.Single(recorder.Named("ai_llm_response_received"));
        Assert.Equal(0, hookCalls);
        interaction.End();
    }

    private sealed class Block : IDisposable
    {
        internal TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal ManualResetEventSlim Release { get; } = new();

        internal void Wait()
        {
            Entered.TrySetResult();
            Release.Wait(Timeout + Timeout);
        }

        public void Dispose() => Release.Dispose();
    }
}
