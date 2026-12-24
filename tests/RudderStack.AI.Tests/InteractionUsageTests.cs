using System.Text.Json.Nodes;
using Microsoft.Extensions.Time.Testing;
using RudderStack.AI.TestKit;
using Xunit;

namespace RudderStack.AI.Tests;

public sealed class InteractionUsageTests : IDisposable
{
    public InteractionUsageTests() => RudderStackAI.ResetForTests();

    public void Dispose() => RudderStackAI.ResetForTests();

    [Fact]
    public void GetUsage_ReadsCurrentSegmentIncludingOverflow_WithoutChangingResponse()
    {
        var recorder = Captured.Configure(o => o.Limits = new Limits(MaxCallsPerInteraction: 1));
        RudderStackAI.Clock = new FakeTimeProvider();
        var priced = new LlmCall { Provider = "openai", Model = "test-usage", InputTokens = 12, CostUsd = 0.25, AgentName = "agent" };
        var unpriced = priced with { InputTokens = 8, OutputTokens = 3, CostUsd = null, CallPurpose = "in_tool" };

        var read = Run(true)!;
        Run(false);

        var responses = recorder.Named("ai_response_received");
        Assert.Equal(4, responses.Count);
        for (var index = 0; index < 2; index++)
        {
            responses[index].Remove("interaction_id");
            responses[index].Remove("conversation_id");
            responses[index + 2].Remove("interaction_id");
            responses[index + 2].Remove("conversation_id");
            Assert.True(JsonNode.DeepEquals(responses[index], responses[index + 2]));
        }
        MatchesResponse(read.Value.BeforePause, responses[0]);
        MatchesResponse(read.Value.Final, responses[1]);

        (InteractionUsage BeforePause, InteractionUsage Final)? Run(bool readUsage)
        {
            var interaction = RudderStackAI.StartInteraction(new() { UserId = "u" });
            interaction.RecordCall(priced);
            var first = readUsage ? interaction.GetUsage() : null;
            interaction.RecordCall(unpriced);
            InteractionUsage? beforePause = null;
            if (first is not null)
            {
                Assert.Equal(1, first.CallCount);
                Assert.Equal(12, first.TotalTokens);
                Assert.Equal(0.25, first.CostUsd);
                var current = interaction.GetUsage();
                Assert.Equal(2, current.CallCount);
                Assert.Equal(23, current.TotalTokens);
                Assert.Null(current.CostUsd);
                Assert.Null(current.CostSource);
                Assert.Collection(current.Breakdown,
                    entry => { Assert.Equal("agent", entry.AgentName); Assert.Null(entry.CallPurpose); Assert.Equal(0.25, entry.CostUsd); },
                    entry => { Assert.Equal("agent", entry.AgentName); Assert.Equal("in_tool", entry.CallPurpose); Assert.Null(entry.CostUsd); });
                beforePause = interaction.GetUsage();
            }
            interaction.End(new EndOptions { Status = "paused" });
            if (readUsage)
            {
                var paused = interaction.GetUsage();
                Assert.Equal(0, paused.CallCount);
                Assert.Empty(paused.Breakdown);
            }
            interaction.RecordCall(priced);
            interaction.End();
            return beforePause is null ? null : (beforePause, interaction.GetUsage());
        }
    }

    [Fact]
    public void GetUsage_LeavesOutRedundantParentSpan_WithoutCompletingLiveAncestry()
    {
        var recorder = Captured.Configure();
        var interaction = RudderStackAI.StartInteraction(new() { UserId = "u" });
        var parent = Span("parent", null);
        var child = Span("child", "between");
        interaction.RecordSpanAncestry("trace", "between", "parent");
        interaction.RecordCall(new LlmCall { Provider = "openai", Model = "test-usage", Integration = "tracing", InputTokens = 100, Span = parent });
        interaction.RecordCall(new LlmCall { Provider = "openai", Model = "test-usage", Integration = "tracing", InputTokens = 10, Span = child });

        var usage = interaction.GetUsage();
        Assert.Equal(1, usage.CallCount);
        Assert.Equal(10, usage.InputTokens);
        Assert.Empty(child.Ancestors);
        Assert.False(child.AncestorsComplete);
        interaction.End();
        MatchesResponse(usage, recorder.Response());
        MatchesResponse(interaction.GetUsage(), recorder.Response());

        static SpanSource Span(string id, string? parent) => new()
        {
            TraceId = "trace",
            SpanId = id,
            ParentSpanId = parent,
            RequestModel = "test-usage",
            Start = 1,
            End = 2,
            Usage = true,
            Llm = true,
        };
    }

    [Fact]
    public void GetUsage_AfterEnd_DoesNotFilterSpanCallsAgain()
    {
        var recorder = Captured.Configure();
        var clock = new FakeTimeProvider(DateTimeOffset.UtcNow);
        RudderStackAI.Clock = clock;
        var now = clock.GetUtcNow().ToUnixTimeMilliseconds();
        var interaction = RudderStackAI.StartInteraction(new() { UserId = "u" });
        // The sibling's clock runs ahead, so End keeps both calls.
        Record("prep", now, 0);
        Record("sibling", now + 60_000, 10);
        interaction.End();
        clock.Advance(TimeSpan.FromMinutes(2));

        Assert.Equal(2, interaction.GetUsage().CallCount);
        MatchesResponse(interaction.GetUsage(), recorder.Response());

        void Record(string id, long start, long tokens) => interaction.RecordCall(new LlmCall
        {
            Provider = "openai",
            Model = "test-usage",
            Integration = "tracing",
            InputTokens = tokens,
            Span = new SpanSource { TraceId = "trace", SpanId = id, RequestModel = "test-usage", Start = start, End = start + 1, Usage = tokens > 0, Llm = true },
        });
    }

    [Fact]
    public async Task GetUsage_DoesNotWaitForPricing_InsideHookOrOnAnotherThread()
    {
        Interaction? interaction = null;
        var timeout = TimeSpan.FromSeconds(10);
        var cancellation = TestContext.Current.CancellationToken;
        var insideHook = new TaskCompletionSource<InteractionUsage>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        var recorder = Captured.Configure(options => options.Credits = _ =>
        {
            insideHook.SetResult(interaction!.GetUsage());
            return release.Wait(timeout) ? 3m : null;
        });
        interaction = RudderStackAI.StartInteraction(new() { UserId = "u" });
        var pending = Task.Run(() => interaction.RecordCall(new LlmCall { Provider = "openai", Model = "test-usage", InputTokens = 6 }), cancellation);
        try
        {
            Assert.Equal(0, (await insideHook.Task.WaitAsync(timeout, cancellation)).CallCount);
            var concurrent = await Task.Run(interaction.GetUsage, cancellation).WaitAsync(timeout, cancellation);
            Assert.Equal(0, concurrent.CallCount);
        }
        finally
        {
            release.Set();
            await pending.WaitAsync(timeout, cancellation);
        }
        Assert.Equal(3, interaction.GetUsage().Credits);
        interaction.End();
        MatchesResponse(interaction.GetUsage(), recorder.Response());
    }

    [Fact]
    public void GetUsage_CountsMergedReportPastTheCapWhileItsCreditsArePending()
    {
        Interaction? interaction = null;
        InteractionUsage? pending = null;
        var span = new LlmCall { Provider = "openai", Model = "test-usage", ResponseId = "twin", Integration = "tracing", InputTokens = 10, CostUsd = 0.5 };
        var recorder = Captured.Configure(options =>
        {
            options.Limits = new Limits(MaxCallsPerInteraction: 1);
            options.Credits = input =>
            {
                if (input.InputTokens == 10)
                {
                    interaction!.RecordCall(span with { Integration = "openai", InputTokens = 100, CostUsd = null });
                }
                else
                {
                    pending = interaction!.GetUsage();
                    interaction.End();
                }
                return 1;
            };
        });
        interaction = RudderStackAI.StartInteraction(new() { UserId = "u" });
        interaction.RecordCall(new LlmCall { Provider = "openai", Model = "filler", InputTokens = 1, CostUsd = 0.1, Credits = 1 });
        interaction.RecordCall(span);

        Assert.Equal(2, pending!.CallCount);
        Assert.Equal(101, pending.InputTokens);
        MatchesResponse(pending, recorder.Response());
        MatchesResponse(interaction.GetUsage(), recorder.Response());
    }

    [Fact]
    public void GetUsage_AfterEnd_KeepsEntriesTheEventDroppedToFit()
    {
        var recorder = Captured.Configure();
        var interaction = RudderStackAI.StartInteraction(new() { UserId = "u" });
        for (var index = 0; index < 200; index++)
        {
            interaction.RecordCall(new LlmCall { Provider = "openai", Model = $"test-usage-{index}", InputTokens = 4 });
        }
        interaction.End();
        Assert.True(recorder.Response()["usage_breakdown"]!.AsArray().Count < 200);
        Assert.Equal(200, interaction.GetUsage().Breakdown.Count);
        Assert.Equal(800, interaction.GetUsage().TotalTokens);
    }

    private static void MatchesResponse(InteractionUsage usage, JsonObject response) => Assert.Empty(UsageParity.Differences(usage, response));
}
