using Xunit;

namespace RudderStack.AI.Tests;

public sealed class TwinPricingMatrixTests : IDisposable
{
    private static readonly string[] ArrivalOrders = ["S", "W"];
    private static readonly string[] Outcomes = ["ok", "raises", "slow"];
    private static readonly string[] Interrupts = ["none", "end", "pause"];
    private static readonly string[] ExplicitReports = ["none", "S", "W", "zero on W", "both"];

    public TwinPricingMatrixTests() => RudderStackAI.ResetForTests();

    public void Dispose() => RudderStackAI.ResetForTests();

    public static IEnumerable<TheoryDataRow<string, string, string, string, string?>> Cases() =>
        from first in ArrivalOrders
        from outcome in Outcomes
        from interrupt in Interrupts
        from explicitOn in ExplicitReports
        let earlyWrapper = first == "W" && (outcome != "slow" || explicitOn is "W" or "zero on W" or "both")
        select new TheoryDataRow<string, string, string, string, string?>(first, outcome, interrupt, explicitOn,
            earlyWrapper ? "The pre-existing early wrapper call event is emitted before the tracing twin arrives." : null);

    [Theory]
    [MemberData(nameof(Cases))]
    public async Task TwinPricingMatrix(string first, string outcome, string interrupt, string explicitOn, string? callEventLimit)
    {
        var timeout = TimeSpan.FromSeconds(3);
        var cancellation = TestContext.Current.CancellationToken;
        var firstEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var mergedEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var releaseFirst = new ManualResetEventSlim();
        using var releaseMerged = new ManualResetEventSlim();
        var errors = new System.Collections.Concurrent.ConcurrentQueue<ErrorInfo>();
        Interaction? interaction = null;
        var hookCalls = 0;
        var mergedCalls = 0;
        PausedInteraction? inCallback = null;
        var recorder = Captured.Configure(options =>
        {
            options.EmitLlmCalls = true;
            options.OnError = (_, info) => errors.Enqueue(info);
            options.Credits = input =>
            {
                Interlocked.Increment(ref hookCalls);
                if (input.InputTokens == 100 && input.CostUsd == 0.50)
                {
                    Interlocked.Increment(ref mergedCalls);
                    if (interrupt == "pause") inCallback = interaction!.Pause();
                    mergedEntered.TrySetResult();
                    if (interrupt != "none") releaseMerged.Wait(timeout + timeout, cancellation);
                    if (outcome == "raises") throw new InvalidOperationException("merged credits");
                }
                else if (outcome == "slow" && firstEntered.TrySetResult())
                {
                    releaseFirst.Wait(timeout + timeout, cancellation);
                }
                return input.InputTokens;
            };
        });
        interaction = RudderStackAI.StartInteraction(new() { UserId = "u" });
        var now = RudderStackAI.Clock.GetUtcNow();
        var span = new LlmCall
        {
            Provider = "openai",
            Model = "matrix-test-model",
            ResponseId = "matrix",
            Integration = "tracing",
            InputTokens = 10,
            CostUsd = 0.50,
            Credits = explicitOn is "S" or "both" ? 7 : null,
            StartedAt = now,
            EndedAt = now,
        };
        var wrapper = span with
        {
            Integration = "openai",
            InputTokens = 100,
            CostUsd = null,
            Credits = explicitOn == "W" ? 5 : explicitOn is "zero on W" or "both" ? 0 : null,
        };
        var earlier = first == "S" ? span : wrapper;
        var later = first == "S" ? wrapper : span;
        var firstRunning = outcome == "slow" && earlier.Credits is null;
        var firstReport = Task.CompletedTask;
        var secondReport = Task.CompletedTask;
        Task<PausedInteraction?>? pause = null;
        try
        {
            if (firstRunning)
            {
                firstReport = Task.Run(() =>
                {
                    using var report = first == "W" ? interaction.BeginReport() : null;
                    interaction.RecordCall(earlier);
                }, cancellation);
                await firstEntered.Task.WaitAsync(timeout, cancellation);
            }
            else
            {
                interaction.RecordCall(earlier);
            }

            secondReport = Task.Run(() => interaction.RecordCall(later), cancellation);
            if (explicitOn == "none") await mergedEntered.Task.WaitAsync(timeout, cancellation);
            else await secondReport.WaitAsync(timeout, cancellation);

            if ((explicitOn == "none" || firstRunning) && interrupt != "none")
            {
                if (interrupt == "end")
                {
                    await Task.Run(() => interaction.End(), cancellation).WaitAsync(timeout, cancellation);
                    Assert.False(firstRunning && firstReport.IsCompleted, "the stale hook must still be blocked at End");
                }
                else
                {
                    var pauseStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    pause = Task.Run(() =>
                    {
                        pauseStarted.SetResult();
                        return interaction.Pause();
                    }, cancellation);
                    await pauseStarted.Task.WaitAsync(timeout, cancellation);
                    await Task.Delay(30, cancellation);
                    Assert.False(pause.IsCompleted, "pause must wait for the in-flight hook");
                }
            }
        }
        finally
        {
            releaseMerged.Set();
            releaseFirst.Set();
            await Task.WhenAll(firstReport, secondReport).WaitAsync(timeout, cancellation);
        }

        if (pause is not null)
        {
            Assert.NotNull(await pause.WaitAsync(timeout, cancellation));
            Assert.Null(inCallback);
            if (explicitOn == "none") Assert.Contains(errors, info => info.Kind == ErrorKind.PauseRefused && info.Reason == "in_callback");
        }
        else if (interrupt == "pause")
        {
            Assert.NotNull(await Task.Run(() => interaction.Pause(), cancellation).WaitAsync(timeout, cancellation));
        }
        else
        {
            interaction.End();
        }

        var credits = span.Credits is not null || wrapper.Credits is not null
            ? wrapper.Credits ?? span.Credits : outcome == "raises" || interrupt == "end" ? null : 100;
        var response = recorder.Response();
        Assert.Equal(1, (long?)response["llm_call_count"]);
        Assert.Equal(credits, (double?)response["total_credits"]);
        Assert.Equal(0.50, (double?)response["total_cost_usd"]);
        Assert.Equal("reported", (string?)response["total_cost_source"]);
        var breakdown = Assert.Single(response["usage_breakdown"]!.AsArray());
        AssertNumbers(breakdown!);
        if (callEventLimit is null) AssertNumbers(Assert.Single(recorder.Named("ai_llm_response_received")));
        Assert.Equal(explicitOn == "none" ? 1 : 0, mergedCalls);
        Assert.Equal((earlier.Credits is null ? 1 : 0) + mergedCalls, hookCalls);

        void AssertNumbers(System.Text.Json.Nodes.JsonNode entry)
        {
            Assert.Equal(100, (long?)entry["input_tokens"]);
            Assert.Equal(credits, (double?)entry["credits"]);
            Assert.Equal(0.50, (double?)entry["cost_usd"]);
            Assert.Equal("reported", (string?)entry["cost_source"]);
        }
    }
}
