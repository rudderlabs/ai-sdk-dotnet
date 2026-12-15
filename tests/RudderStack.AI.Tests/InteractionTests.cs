using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Time.Testing;
using RudderStack.AI.Testing;
using Xunit;

namespace RudderStack.AI.Tests;

/// <summary>A <see cref="Recorder"/> as the configured client, and its events by name.</summary>
internal static class Captured
{
    internal static Recorder Configure(Action<AIOptions>? configure = null)
    {
        var recorder = new Recorder();
        RudderStackAI.Configure(o =>
        {
            o.Analytics = recorder;
            configure?.Invoke(o);
        });
        return recorder;
    }

    internal static List<JsonObject> Named(this Recorder recorder, string name) =>
        [.. recorder.Tracks.Where(t => (string?)t["event"] == name).Select(t => t["properties"]!.AsObject())];

    internal static JsonObject Response(this Recorder recorder) => Assert.Single(recorder.Named("ai_response_received"));
}

public sealed class InteractionTests : IDisposable
{
    private const string UserCookie = "rl_user_id=RS_ENC_v3_InVzw6lyXzQyIOKckyI%3D";
    private readonly List<string> warnings = [];

    public InteractionTests()
    {
        RudderStackAI.ResetForTests();
        Warnings.Sink = warnings.Add;
    }

    public void Dispose() => RudderStackAI.ResetForTests();

    [Fact]
    public async Task End_DuringSdkBeforeEndHook_KeepsUserStatusAndResponseText()
    {
        var recorder = Captured.Configure(options => options.CaptureContent = true);
        var interaction = RudderStackAI.StartInteraction(new() { UserId = "u" });
        var ct = TestContext.Current.CancellationToken;
        var bound = TimeSpan.FromSeconds(10);
        var inHook = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseHook = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        interaction.OnBeforeEnd(() =>
        {
            inHook.SetResult();
            releaseHook.Task.WaitAsync(bound, ct).GetAwaiter().GetResult();
        });

        var sdkEnd = Task.Run(() => interaction.End(new() { Status = "incomplete", EndReason = "shutdown" }), ct);
        try
        {
            await inHook.Task.WaitAsync(bound, ct);
            await Task.Run(() => interaction.End(new() { Status = "blocked", ResponseText = "User response" }), ct).WaitAsync(bound, ct);
            var response = recorder.Response();
            Assert.Equal("blocked", (string?)response["response_status"]);
            Assert.Equal("User response", (string?)response["response_text"]);
        }
        finally
        {
            releaseHook.TrySetResult();
            await sdkEnd.WaitAsync(bound, ct);
        }
    }

    [Fact]
    public async Task Interaction_ParallelRecordCall_CountsEveryCall()
    {
        var recorder = Captured.Configure();
        var interaction = RudderStackAI.StartInteraction(new() { UserId = "u" });

        await Task.WhenAll(Enumerable.Range(0, 64).Select(_ => Task.Run(() =>
            interaction.RecordCall(new LlmCall { Provider = "openai", Model = "m", InputTokens = 3, OutputTokens = 2 }))));
        interaction.End();

        var p = recorder.Response();
        Assert.Equal(64, (long)p["llm_call_count"]!);
        Assert.Equal(192, (long)p["total_input_tokens"]!);
        Assert.Equal(128, (long)p["total_output_tokens"]!);
    }

    [Fact]
    public async Task Interaction_CallbackReentry_NoDeadlock()
    {
        Interaction? interaction = null;
        var recorder = Captured.Configure(o => o.Credits = _ =>
        {
            interaction!.RecordToolCall(new ToolCall { Id = "t1", Name = "lookup" });
            return 2;
        });
        interaction = RudderStackAI.StartInteraction(new() { UserId = "u" });

        await Task.Run(() => interaction.RecordCall(new LlmCall { Provider = "openai", Model = "m", InputTokens = 1 }))
            .WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        interaction.End();

        var p = recorder.Response();
        Assert.Equal(1, (long)p["tool_call_count"]!);
        Assert.Equal(2, (double)p["total_credits"]!);
    }

    [Fact]
    public void OutsideInteraction_EachCallOwnAnswer()
    {
        var recorder = Captured.Configure();

        Report();
        Report();
        using (RudderStackAI.UseContext(new AIContextValues { UserId = "u" })) Report();

        Assert.Empty(recorder.Named("ai_user_prompt_created"));
        var answers = recorder.Named("ai_response_received");
        Assert.Equal(3, answers.Select(p => (string?)p["interaction_id"]).Distinct().Count());
        Assert.Equal(["system", "system", "user"], answers.Select(p => (string?)p["trigger"]));
        Assert.All(answers, p => Assert.Equal(1, (long)p["llm_call_count"]!));
        Assert.Null(RudderStackAI.CurrentInteraction);

        static void Report()
        {
            var (interaction, ephemeral) = RudderStackAI.InteractionForCall(null, "openai");
            Assert.True(ephemeral);
            interaction.RecordCall(new LlmCall { Provider = "openai", Model = "m" });
            interaction.End();
        }
    }

    [Fact]
    public void Call_AfterInteractionEnded_SeparateAnswerWithParentInteractionId()
    {
        var recorder = Captured.Configure();
        var interaction = RudderStackAI.StartInteraction(new() { UserId = "u" });

        using (interaction.Activate())
        {
            interaction.End();
            for (var n = 0; n < 2; n++)
            {
                var (late, ephemeral) = RudderStackAI.InteractionForCall(null, "openai");
                Assert.True(ephemeral);
                late.RecordCall(new LlmCall { Provider = "openai", Model = "m" });
                late.End();
            }
        }

        var answers = recorder.Named("ai_response_received");
        Assert.Equal(3, answers.Count);
        Assert.All(answers.Skip(1), p => Assert.Equal(interaction.Id, (string?)p["parent_interaction_id"]));
        Assert.Single(warnings, w => w.Contains("ran after its interaction ended", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Activate_InsideReturnedAsyncMethod_DoesNotLeakToCaller()
    {
        Captured.Configure();
        var interaction = RudderStackAI.StartInteraction(new() { UserId = "u" });

        await ActivateAsync(interaction);

        Assert.Null(RudderStackAI.CurrentInteraction);
        Assert.Same(interaction, await interaction.RunAsync(() => Task.FromResult(RudderStackAI.CurrentInteraction)));
        Assert.Null(RudderStackAI.CurrentInteraction);

        static async Task ActivateAsync(Interaction interaction)
        {
            interaction.Activate();
            await Task.Yield();
            Assert.Same(interaction, RudderStackAI.CurrentInteraction);
        }
    }

    [Fact]
    public void Interaction_RecordCompaction_CountsPerSegment()
    {
        var recorder = Captured.Configure();
        var interaction = RudderStackAI.StartInteraction(new() { UserId = "u" });

        interaction.RecordCompaction(2);
        interaction.RecordCompaction(-1);
        interaction.End(new EndOptions { Status = "paused" });
        interaction.RecordCompaction();
        interaction.End();
        interaction.RecordCompaction();

        var answers = recorder.Named("ai_response_received");
        Assert.Equal([2, 1], answers.Select(p => (long)p["compaction_count"]!));
        Assert.Equal(1, (long)answers[1]["pause_count"]!);
    }

    [Fact]
    public void UnpricedInteraction_DropsReservedTotalCostSource()
    {
        var recorder = Captured.Configure();
        var interaction = RudderStackAI.StartInteraction(new() { UserId = "u" });
        interaction.RecordCall(new LlmCall { Provider = "openai", Model = "m", InputTokens = 10, UsageUnknown = true });
        interaction.End(new EndOptions
        {
            ExtraProperties = new Dictionary<string, object?> { ["total_cost_source"] = "reported", ["custom"] = "kept" },
        });

        var response = recorder.Response();
        Assert.False(response.ContainsKey("total_cost_usd"));
        Assert.False(response.ContainsKey("total_cost_source"));
        Assert.Equal("kept", (string?)response["custom"]);
    }

    [Fact]
    public void Overflow_FoldedGroup_CostOnlyWhenEveryReportHadOne()
    {
        var recorder = Captured.Configure(o => o.Limits = new Limits(MaxCallsPerInteraction: 1));

        Answer(0.5);
        Answer(null);

        var answers = recorder.Named("ai_response_received");
        var folded = answers[0]["usage_breakdown"]![1]!;
        Assert.Equal(2, (long)folded["call_count"]!);
        Assert.Equal(0.75, (double)folded["cost_usd"]!);
        Assert.Equal(1.75, (double)answers[0]["total_cost_usd"]!);
        Assert.False(answers[1]["usage_breakdown"]![1]!.AsObject().ContainsKey("cost_usd"));
        Assert.False(answers[1].ContainsKey("total_cost_usd"));

        static void Answer(double? last)
        {
            var interaction = RudderStackAI.StartInteraction(new() { UserId = "u" });
            interaction.RecordCall(new LlmCall { Provider = "openai", Model = "a", CostUsd = 1 });
            interaction.RecordCall(new LlmCall { Provider = "openai", Model = "b", CostUsd = 0.25 });
            interaction.RecordCall(new LlmCall { Provider = "openai", Model = "b", CostUsd = last });
            interaction.End();
        }
    }

    [Fact]
    public void Registry_TtlSweepOnStartAndEnd_NoTimer()
    {
        var clock = new FakeTimeProvider(DateTimeOffset.FromUnixTimeSeconds(1_700_000_000));
        RudderStackAI.Clock = clock;
        var recorder = Captured.Configure(o => o.Limits = new Limits(InteractionTtl: TimeSpan.FromMinutes(1)));
        var stale = RudderStackAI.StartInteraction(new() { UserId = "u", Trigger = "system" });
        var paused = RudderStackAI.StartInteraction(new() { UserId = "u", Trigger = "system" });
        paused.End(new EndOptions { Status = "paused" });

        clock.Advance(TimeSpan.FromMinutes(2));
        Assert.Single(recorder.Named("ai_response_received")); // no timer: only the pause so far

        RudderStackAI.StartInteraction(new() { UserId = "u", Trigger = "system" }).End();

        var ended = recorder.Named("ai_response_received").Single(p => (string?)p["interaction_id"] == stale.Id);
        Assert.Equal("incomplete", (string?)ended["response_status"]);
        Assert.Equal("ttl_expired", (string?)ended["end_reason"]);
        Assert.True(paused.Paused);
    }

    [Fact]
    public async Task RunInteractionAsync_Exception_RethrownSameInstanceStackIntact()
    {
        var recorder = Captured.Configure();
        var thrown = new InvalidOperationException("boom");

        var caught = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            RudderStackAI.RunInteractionAsync(new() { UserId = "u" }, _ => Fail(thrown)));

        Assert.Same(thrown, caught);
        Assert.Contains(nameof(Fail), caught.StackTrace, StringComparison.Ordinal);
        var p = recorder.Response();
        Assert.Equal("error", (string?)p["response_status"]);
        Assert.Equal("app_error", (string?)p["error_type"]);

        [MethodImpl(MethodImplOptions.NoInlining)]
        static async Task<int> Fail(Exception error)
        {
            await Task.Yield();
            throw error;
        }
    }

    [Fact]
    public void RecordCall_NegativeTokens_CountAsZero()
    {
        var recorder = Captured.Configure(o =>
        {
            o.EmitLlmCalls = true;
            o.Prices = new Dictionary<string, ModelPrice> { ["m"] = new(1, 1) };
        });
        var interaction = RudderStackAI.StartInteraction(new() { UserId = "u" });

        interaction.RecordCall(new LlmCall { Provider = "openai", Model = "m", InputTokens = -5, OutputTokens = -1, ReasoningTokens = -2, CachedInputTokens = -3 });
        interaction.RecordCall(new LlmCall { Provider = "openai", Model = "m", InputTokens = 10, UsageUnknown = true });
        interaction.End();

        var p = recorder.Response();
        Assert.Equal(10, (long)p["total_input_tokens"]!);
        Assert.Equal(0, (long)p["total_output_tokens"]!);
        Assert.Equal(0, (long)p["total_reasoning_tokens"]!);
        Assert.False(p.ContainsKey("total_cost_usd")); // the unknown usage is unpriced, never a 0
        var calls = recorder.Named("ai_llm_response_received");
        Assert.Equal(0, (double)calls[0]["cost_usd"]!);
        Assert.False(calls[1].ContainsKey("cost_usd"));
    }

    [Fact]
    public void Totals_LargeValues_NoOverflow()
    {
        var recorder = Captured.Configure();
        var interaction = RudderStackAI.StartInteraction(new() { UserId = "u" });

        for (var n = 0; n < 3; n++)
        {
            interaction.RecordCall(new LlmCall { Provider = "openai", Model = "m", InputTokens = long.MaxValue, OutputTokens = long.MaxValue / 2 });
        }
        interaction.End();

        var p = recorder.Response();
        Assert.Equal(long.MaxValue, (long)p["total_input_tokens"]!);
        Assert.Equal(long.MaxValue, (long)p["total_output_tokens"]!);
        Assert.Equal(long.MaxValue, (long)p["total_tokens"]!);
        Assert.Equal(long.MaxValue, (long)p["usage_breakdown"]![0]!["input_tokens"]!);
    }

    [Fact]
    public async Task Stream_DisposeRacesEnd_CallRecordedOnce()
    {
        var recorder = Captured.Configure();
        var interaction = RudderStackAI.StartInteraction(new() { UserId = "u" });
        var close = interaction.StreamOpened();
        using var reporting = new ManualResetEventSlim();

        var report = Task.Run(() =>
        {
            using (interaction.BeginReport())
            {
                reporting.Set();
                Thread.Sleep(200);
                interaction.RecordCall(new LlmCall { Provider = "openai", Model = "m", InputTokens = 7 });
            }
            close();
            close();
        }, TestContext.Current.CancellationToken);
        reporting.Wait(TestContext.Current.CancellationToken);
        interaction.End();
        await report;

        var p = recorder.Response();
        Assert.Equal(1, (long)p["llm_call_count"]!);
        Assert.Equal(7, (long)p["total_input_tokens"]!);
    }

    [Fact]
    public async Task Stream_CancelFinish_NeverWaits()
    {
        var recorder = Captured.Configure();
        var interaction = RudderStackAI.StartInteraction(new() { UserId = "u" });
        using var release = new ManualResetEventSlim();
        using var reporting = new ManualResetEventSlim();
        var report = Task.Run(() =>
        {
            using (interaction.BeginReport())
            {
                reporting.Set();
                release.Wait();
            }
        }, TestContext.Current.CancellationToken);
        reporting.Wait(TestContext.Current.CancellationToken);

        var watch = Stopwatch.StartNew();
        Interaction? current = null;
        await foreach (var item in interaction.Bind(Items()))
        {
            break;
        }
        watch.Stop();
        release.Set();
        await report;

        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(2), watch.Elapsed.ToString());
        var p = recorder.Response();
        Assert.Equal("cancelled", (string?)p["response_status"]);
        Assert.Equal("cancelled", (string?)p["error_type"]);
        Assert.True((bool)p["client_disconnected"]!);
        Assert.Same(interaction, current);

        // The stream itself runs with its interaction current.
        async IAsyncEnumerable<int> Items()
        {
            for (var n = 0; ; n++)
            {
                await Task.Yield();
                current = RudderStackAI.CurrentInteraction;
                yield return n;
            }
        }
    }

    [Fact]
    public async Task RunInteractionStream_EndsWhenEnumerationCompletes()
    {
        var recorder = Captured.Configure();

        var items = new List<int>();
        await foreach (var item in RudderStackAI.RunInteractionStream(new() { UserId = "u" }, Items)) items.Add(item);

        Assert.Equal([1, 2], items);
        Assert.Equal("success", (string?)recorder.Response()["response_status"]);
        Assert.Equal(1, (long)recorder.Response()["llm_call_count"]!);

        static async IAsyncEnumerable<int> Items(Interaction interaction)
        {
            await Task.Yield();
            yield return 1;
            RudderStackAI.CurrentInteraction!.RecordCall(new LlmCall { Provider = "openai", Model = "m" });
            yield return 2;
        }
    }

    // Node run(): a fresh run keeps the caller's context and merges only the interaction's agentVersion and variant.
    [Fact]
    public async Task CurrentContext_InsideFreshInteraction_CallerContextWithAgentVersionAndVariant()
    {
        Captured.Configure();

        using (RudderStackAI.UseContext(new AIContextValues { Feature = "outer", AgentVersion = "v1" }))
        {
            var ambient = RudderStackAI.CurrentContext;

            var inRun = await RudderStackAI.RunInteractionAsync(
                new() { CookieHeader = UserCookie, Variant = "b" }, _ => Task.FromResult(RudderStackAI.CurrentContext));
            AssertFresh(inRun, "v1", "b");
            Assert.NotNull(inRun!.Cookies); // the options-built context: cookies stay for nested calls to read
            Assert.Same(ambient, RudderStackAI.CurrentContext);

            var started = RudderStackAI.StartInteraction(new() { AgentVersion = "v2", Feature = "own" });
            var inStarted = await started.RunAsync(() => Task.FromResult(RudderStackAI.CurrentContext));
            started.End();
            AssertFresh(inStarted, "v2", null);
            Assert.Same(ambient, RudderStackAI.CurrentContext);

            var bound = RudderStackAI.StartInteraction(new() { Variant = "c" });
            var inStream = new List<AIContextValues?>();
            await foreach (var item in bound.Bind(Contexts())) inStream.Add(item);
            AssertFresh(Assert.Single(inStream), "v1", "c");
            Assert.Same(ambient, RudderStackAI.CurrentContext);
        }

        static async IAsyncEnumerable<AIContextValues?> Contexts()
        {
            await Task.Yield();
            yield return RudderStackAI.CurrentContext;
        }

        static void AssertFresh(AIContextValues? context, string agentVersion, string? variant)
        {
            Assert.NotNull(context);
            Assert.Equal("outer", context.Feature);
            Assert.Equal(agentVersion, context.AgentVersion);
            Assert.Equal(variant, context.Variant);
            Assert.Null(context.ConversationId);
            Assert.Null(context.UserId);
            Assert.Null(context.IdentityFromCookies);
        }
    }

    [Fact]
    public async Task NestedInteraction_NoConversationId_GetsItsOwnAndRereadsCookies()
    {
        var recorder = Captured.Configure();
        Interaction? inner = null;

        var outer = await RudderStackAI.RunInteractionAsync(new() { CookieHeader = UserCookie, Trigger = "system" }, async o =>
        {
            await RudderStackAI.RunInteractionAsync(new() { Trigger = "system" }, i =>
            {
                inner = i;
                return Task.FromResult(i.RecordCall(new LlmCall { Provider = "openai", Model = "m" }));
            });
            return o;
        });

        Assert.NotEqual(outer.ConversationId, inner!.ConversationId);
        Assert.Equal("usér_42 ✓", inner.UserId);
        var conversations = recorder.Named("ai_response_received").Select(p => (string?)p["conversation_id"]).ToList();
        Assert.Equal([inner.ConversationId, outer.ConversationId], conversations);
    }

    // Node #savedScope(): a resumed or paused interaction runs in its own scope, its identity already resolved.
    [Fact]
    public async Task CurrentContext_AfterPauseOrResume_IsTheInteractionsOwnScope()
    {
        Captured.Configure();

        var paused = RudderStackAI.StartInteraction(new() { CookieHeader = UserCookie, Trigger = "system" });
        paused.End(new EndOptions { Status = "paused" });
        AssertOwn(paused, await paused.RunAsync(() => Task.FromResult(RudderStackAI.CurrentContext)));

        var resumed = RudderStackAI.StartInteraction(new() { CookieHeader = UserCookie, Trigger = "system" });
        resumed.Resumed = true;
        AssertOwn(resumed, await resumed.RunAsync(() => Task.FromResult(RudderStackAI.CurrentContext)));
        Assert.Null(RudderStackAI.CurrentContext);

        static void AssertOwn(Interaction interaction, AIContextValues? scope)
        {
            Assert.NotNull(scope);
            Assert.Equal(interaction.ConversationId, scope.ConversationId);
            Assert.Equal("usér_42 ✓", scope.UserId);
            Assert.False(scope.IdentityFromCookies);
        }
    }

    [Fact]
    public void MaxOpenInteractions_OverCap_UntrackedUntilOneEnds()
    {
        var errors = new List<ErrorInfo>();
        var recorder = Captured.Configure(o =>
        {
            o.Limits = new Limits(MaxOpenInteractions: 2);
            o.OnError = (_, info) => errors.Add(info);
        });
        var first = RudderStackAI.StartInteraction(new() { UserId = "u", Trigger = "system" });
        RudderStackAI.StartInteraction(new() { UserId = "u", Trigger = "system" });

        var over = RudderStackAI.StartInteraction(new() { UserId = "u" });
        var overToo = RudderStackAI.StartInteraction(new() { UserId = "u", Trigger = "system" });
        Assert.False(over.RecordCall(new LlmCall { Provider = "openai", Model = "m" }));
        over.End();
        overToo.End();
        Assert.Empty(recorder.Tracks);
        Assert.Equal("maxOpenInteractions", Assert.Single(errors, e => e.Kind == ErrorKind.LimitReached).Where);

        first.End();
        var freed = RudderStackAI.StartInteraction(new() { UserId = "u", Trigger = "system" });
        Assert.True(freed.RecordCall(new LlmCall { Provider = "openai", Model = "m" }));
        freed.End();

        Assert.Equal([first.Id, freed.Id], recorder.Named("ai_response_received").Select(p => (string?)p["interaction_id"]));
    }

    [Fact]
    public async Task StartInteraction_InternalFailure_UntrackedAndWorkStillRuns()
    {
        var errors = new List<ErrorInfo>();
        var recorder = Captured.Configure(o => o.OnError = (_, info) => errors.Add(info));
        RudderStackAI.Clock = new FailingClock();

        var ran = await RudderStackAI.RunInteractionAsync(new() { UserId = "u" }, interaction =>
        {
            Assert.Same(interaction, RudderStackAI.CurrentInteraction);
            Assert.False(interaction.RecordCall(new LlmCall { Provider = "openai", Model = "m" }));
            return Task.FromResult(true);
        });
        RudderStackAI.Clock = TimeProvider.System;

        Assert.True(ran);
        Assert.Empty(recorder.Tracks);
        Assert.Equal("StartInteraction", Assert.Single(errors, e => e.Kind == ErrorKind.Internal).Where);
    }

    [Fact]
    public async Task Interaction_CallbackReentryFromAnotherThread_NoDeadlock()
    {
        Interaction? interaction = null;
        var recorder = Captured.Configure(o => o.Credits = _ =>
        {
            RecordToolFromAnotherThread(interaction!, "t1");
            return 2;
        });
        interaction = RudderStackAI.StartInteraction(new() { UserId = "u" });

        await Task.Run(() => interaction.RecordCall(new LlmCall { Provider = "openai", Model = "m", InputTokens = 1 }))
            .WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        interaction.End();

        var p = recorder.Response();
        Assert.Equal(1, (long)p["tool_call_count"]!);
        Assert.Equal(2, (double)p["total_credits"]!);
    }

    [Fact]
    public async Task ToolResult_ConverterRecordsFromAnotherThread_NoDeadlock()
    {
        var recorder = Captured.Configure(o => o.EventRules = new Dictionary<string, ToolEventRule> { ["fetch"] = "fetched" });
        var interaction = RudderStackAI.StartInteraction(new() { UserId = "u" });
        var result = new Reentrant(interaction);

        await Task.Run(() =>
        {
            interaction.RecordToolCall(new ToolCall { Id = "t1", Name = "fetch" });
            interaction.RecordToolResult(new ToolResult { Id = "t1", Error = false, Result = result });
        }, TestContext.Current.CancellationToken).WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        interaction.End();

        Assert.Equal(2, (long)recorder.Response()["tool_call_count"]!);
        Assert.Equal("success", (string?)Assert.Single(recorder.Named("fetched"))["tool_status"]);
    }

    [Fact]
    public void RecordCall_ResponseId_DedupedPerProviderAcrossPause()
    {
        var recorder = Captured.Configure();
        var interaction = RudderStackAI.StartInteraction(new() { UserId = "u" });

        Assert.True(interaction.RecordCall(new LlmCall { Provider = "openai", Model = "m", ResponseId = "r1" }));
        Assert.False(interaction.RecordCall(new LlmCall { Provider = "openai", Model = "m", ResponseId = "r1" }));
        Assert.True(interaction.RecordCall(new LlmCall { Provider = "anthropic", Model = "m", ResponseId = "r1" }));
        interaction.End(new EndOptions { Status = "paused" });
        Assert.False(interaction.RecordCall(new LlmCall { Provider = "openai", Model = "m", ResponseId = "r1" }));
        Assert.True(interaction.RecordCall(new LlmCall { Provider = "openai", Model = "m", ResponseId = "r2" }));
        interaction.End();

        Assert.Equal([2L, 1L], recorder.Named("ai_response_received").Select(p => (long)p["llm_call_count"]!));
    }

    [Fact]
    public void RecordCall_ReasoningTokens_CappedAtOutputTokens()
    {
        var recorder = Captured.Configure(o => o.EmitLlmCalls = true);
        var interaction = RudderStackAI.StartInteraction(new() { UserId = "u" });

        interaction.RecordCall(new LlmCall { Provider = "openai", Model = "m", OutputTokens = 10, ReasoningTokens = 50 });
        interaction.RecordCall(new LlmCall { Provider = "openai", Model = "m", OutputTokens = 10, ReasoningTokens = 4 });
        interaction.End();

        Assert.Equal(14, (long)recorder.Response()["total_reasoning_tokens"]!);
        Assert.Equal([10L, 4L], recorder.Named("ai_llm_response_received").Select(p => (long)p["reasoning_tokens"]!));
    }

    [Fact]
    public void RecordCall_FirstToken_MarksTheAnswerEarliestWins()
    {
        var clock = new FakeTimeProvider(DateTimeOffset.FromUnixTimeSeconds(1_700_000_000));
        RudderStackAI.Clock = clock;
        var recorder = Captured.Configure();
        var start = clock.GetUtcNow();
        var interaction = RudderStackAI.StartInteraction(new() { UserId = "u" });
        clock.Advance(TimeSpan.FromSeconds(1));

        interaction.RecordCall(new LlmCall { Provider = "openai", Model = "m", StartedAt = start.AddMilliseconds(100), FirstTokenAt = start.AddMilliseconds(500) });
        interaction.RecordCall(new LlmCall { Provider = "openai", Model = "m", StartedAt = start.AddMilliseconds(50), FirstTokenAt = start.AddMilliseconds(300) });
        interaction.End();

        Assert.Equal(300, (long)recorder.Response()["time_to_first_token_ms"]!);
    }

    [Theory]
    [InlineData(-500, null)] // before the interaction started
    [InlineData(200, "rate_limit")] // a failed attempt's first token is not the answer's
    [InlineData(200, "")] // an empty error type still counts the call as failed
    public void RecordCall_FirstToken_IgnoredBeforeStartOrWhenFailed(int firstTokenMs, string? errorType)
    {
        var clock = new FakeTimeProvider(DateTimeOffset.FromUnixTimeSeconds(1_700_000_000));
        RudderStackAI.Clock = clock;
        var recorder = Captured.Configure(o => o.EmitLlmCalls = true);
        var start = clock.GetUtcNow();
        var interaction = RudderStackAI.StartInteraction(new() { UserId = "u" });
        clock.Advance(TimeSpan.FromSeconds(1));

        interaction.RecordCall(new LlmCall
        {
            Provider = "openai",
            Model = "m",
            ErrorType = errorType,
            StartedAt = start.AddSeconds(-1),
            FirstTokenAt = start.AddMilliseconds(firstTokenMs),
        });
        interaction.End();

        Assert.NotNull(Assert.Single(recorder.Named("ai_llm_response_received"))["time_to_first_token_ms"]);
        Assert.False(recorder.Response().ContainsKey("time_to_first_token_ms"));
    }

    [Theory]
    [InlineData(null, false, true)]
    [InlineData(null, true, true)]
    [InlineData(null, false, false)]
    [InlineData("timeout", false, true)]
    public void RecordCall_Duplicate_PreservesRetainedTimingAndOutcome(string? error, bool enrich, bool hasFirstToken)
    {
        var clock = new FakeTimeProvider(DateTimeOffset.FromUnixTimeSeconds(1_700_000_000));
        RudderStackAI.Clock = clock;
        var recorder = Captured.Configure(o => o.EmitLlmCalls = true);
        var start = clock.GetUtcNow();
        var interaction = RudderStackAI.StartInteraction(new() { UserId = "u" });
        clock.Advance(TimeSpan.FromSeconds(1));
        var first = new LlmCall
        {
            Provider = "openai",
            Model = "m",
            ResponseId = "r1",
            ErrorType = error,
            InputTokens = 7,
            OutputText = hasFirstToken ? "answer" : "",
            StartedAt = start,
            FirstTokenAt = hasFirstToken ? start.AddMilliseconds(500) : null,
        };

        Assert.True(interaction.RecordCall(first));
        Assert.False(interaction.RecordCall(first with
        {
            ErrorType = null,
            FirstTokenAt = start.AddMilliseconds(200),
            CallPurpose = enrich ? "answer" : null,
            InputTokens = 99,
        }));
        interaction.End();

        var answer = recorder.Response();
        Assert.Equal(1L, (long?)answer["llm_call_count"]);
        Assert.Equal(7L, (long?)answer["total_input_tokens"]);
        Assert.Equal(error switch { null => "success", "timeout" => "timeout", "cancelled" => "cancelled", _ => "error" }, (string?)answer["response_status"]);
        Assert.Equal(error is null && hasFirstToken ? 500L : null, (long?)answer["time_to_first_token_ms"]);
        var callEvent = Assert.Single(recorder.Named("ai_llm_response_received"));
        Assert.Equal(hasFirstToken ? 500L : null, (long?)callEvent["time_to_first_token_ms"]);
        Assert.Equal(error, (string?)callEvent["error_type"]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RecordCall_Twin_FillsMissingAnswerFirstToken(bool spanFirst)
    {
        var clock = new FakeTimeProvider(DateTimeOffset.FromUnixTimeSeconds(1_700_000_000));
        RudderStackAI.Clock = clock;
        var recorder = Captured.Configure(o => o.EmitLlmCalls = true);
        var start = clock.GetUtcNow();
        var interaction = RudderStackAI.StartInteraction(new() { UserId = "u" });
        clock.Advance(TimeSpan.FromSeconds(1));
        var first = new LlmCall
        {
            Provider = "openai",
            Model = "m",
            ResponseId = "r1",
            InputTokens = 7,
            StartedAt = start,
            Integration = spanFirst ? "tracing" : null,
        };

        Assert.True(interaction.RecordCall(first));
        interaction.RecordCall(first with { Integration = spanFirst ? null : "tracing", FirstTokenAt = start.AddMilliseconds(200) });
        interaction.End();

        Assert.Equal(1L, (long?)recorder.Response()["llm_call_count"]);
        Assert.Equal(7L, (long?)recorder.Response()["total_input_tokens"]);
        Assert.Equal(200L, (long?)recorder.Response()["time_to_first_token_ms"]);
    }

    [Fact]
    public void RecordCall_WhilePaused_DoesNotMarkTheResumedAnswersFirstToken()
    {
        var clock = new FakeTimeProvider(DateTimeOffset.FromUnixTimeSeconds(1_700_000_000));
        RudderStackAI.Clock = clock;
        var recorder = Captured.Configure(o => o.EmitLlmCalls = true);
        var start = clock.GetUtcNow();
        var interaction = RudderStackAI.StartInteraction(new() { UserId = "u" });
        interaction.Pause();
        clock.Advance(TimeSpan.FromSeconds(1));
        // The first token lands at the record's instant, which is also the resumed segment's start.
        interaction.RecordCall(new LlmCall
        {
            Provider = "openai",
            Model = "m",
            StartedAt = start.AddMilliseconds(900),
            FirstTokenAt = start.AddMilliseconds(1000),
            EndedAt = start.AddMilliseconds(1000),
        });
        interaction.End();

        Assert.False(recorder.Named("ai_response_received").Last().ContainsKey("time_to_first_token_ms"));
    }

    [Fact]
    public void RecordCall_FirstToken_DroppedWhenALaterTwinFailsTheCall()
    {
        var clock = new FakeTimeProvider(DateTimeOffset.FromUnixTimeSeconds(1_700_000_000));
        RudderStackAI.Clock = clock;
        var recorder = Captured.Configure();
        var start = clock.GetUtcNow();
        var interaction = RudderStackAI.StartInteraction(new() { UserId = "u" });
        clock.Advance(TimeSpan.FromSeconds(1));
        var manual = new LlmCall { Provider = "openai", Model = "m", ResponseId = "r1", StartedAt = start, FirstTokenAt = start.AddMilliseconds(5) };

        Assert.True(interaction.RecordCall(manual));
        // The tracing report corrects the same response to a timeout.
        interaction.RecordCall(manual with { Integration = "tracing", ErrorType = "timeout", FirstTokenAt = null });
        Assert.True(interaction.RecordCall(manual with { ResponseId = "r2", StartedAt = start.AddMilliseconds(10), FirstTokenAt = start.AddMilliseconds(30) }));
        interaction.End();

        var answer = recorder.Response();
        Assert.Equal(2L, (long?)answer["llm_call_count"]);
        Assert.Equal(1L, (long?)answer["usage_breakdown"]![0]!["error_count"]);
        Assert.Equal("success", (string?)answer["response_status"]);
        Assert.Equal(30L, (long?)answer["time_to_first_token_ms"]);
    }

    [Fact]
    public void RecordCall_FirstToken_IgnoredWhenASuccessfulTwinJoinsAFailedCall()
    {
        var clock = new FakeTimeProvider(DateTimeOffset.FromUnixTimeSeconds(1_700_000_000));
        RudderStackAI.Clock = clock;
        var recorder = Captured.Configure();
        var start = clock.GetUtcNow();
        var interaction = RudderStackAI.StartInteraction(new() { UserId = "u" });
        clock.Advance(TimeSpan.FromSeconds(1));
        var failed = new LlmCall { Provider = "openai", Model = "m", ResponseId = "r2", ErrorType = "timeout", StartedAt = start };

        Assert.True(interaction.RecordCall(failed));
        // The merged call keeps the wrapper's failure.
        interaction.RecordCall(failed with { Integration = "tracing", ErrorType = null, FirstTokenAt = start.AddMilliseconds(200) });
        interaction.End();

        var answer = recorder.Response();
        Assert.Equal(1L, (long?)answer["llm_call_count"]);
        Assert.Equal(1L, (long?)answer["usage_breakdown"]![0]!["error_count"]);
        Assert.Equal("timeout", (string?)answer["response_status"]);
        Assert.False(answer.ContainsKey("time_to_first_token_ms"));
    }

    [Fact]
    public void RecordCall_FirstToken_OfACallThatEndsBeforeItStarts_IsNotTheAnswers()
    {
        var clock = new FakeTimeProvider(DateTimeOffset.FromUnixTimeSeconds(1_700_000_000));
        RudderStackAI.Clock = clock;
        var recorder = Captured.Configure();
        var start = clock.GetUtcNow();
        var interaction = RudderStackAI.StartInteraction(new() { UserId = "u" });
        clock.Advance(TimeSpan.FromSeconds(1));

        interaction.RecordCall(new LlmCall
        {
            Provider = "openai",
            Model = "m",
            StartedAt = start.AddMilliseconds(90),
            FirstTokenAt = start.AddMilliseconds(30),
            EndedAt = start.AddMilliseconds(30),
        });
        interaction.End();

        Assert.False(recorder.Response().ContainsKey("time_to_first_token_ms"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RecordCall_FirstToken_BeforeTheStart_KeepsItsTwinsToken(bool spanFirst)
    {
        var clock = new FakeTimeProvider(DateTimeOffset.FromUnixTimeSeconds(1_700_000_000));
        RudderStackAI.Clock = clock;
        var recorder = Captured.Configure();
        var start = clock.GetUtcNow();
        var interaction = RudderStackAI.StartInteraction(new() { UserId = "u" });
        clock.Advance(TimeSpan.FromSeconds(1));
        var manual = new LlmCall
        {
            Provider = "openai",
            Model = "m",
            ResponseId = "r1",
            StartedAt = start.AddMilliseconds(-600),
            FirstTokenAt = start.AddMilliseconds(-500),
            EndedAt = start.AddMilliseconds(500),
        };
        var span = manual with { Integration = "tracing", FirstTokenAt = start.AddMilliseconds(200) };

        LlmCall[] reports = spanFirst ? [span, manual] : [manual, span];
        foreach (var call in reports) interaction.RecordCall(call);
        interaction.End();

        Assert.Equal(200L, (long?)recorder.Response()["time_to_first_token_ms"]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RecordCall_FirstToken_PastTheCallCap_MarksTheAnswerAtOnce(bool twin)
    {
        var clock = new FakeTimeProvider(DateTimeOffset.FromUnixTimeSeconds(1_700_000_000));
        RudderStackAI.Clock = clock;
        var recorder = Captured.Configure(o => o.Limits = new Limits(MaxCallsPerInteraction: 1));
        var start = clock.GetUtcNow();
        var interaction = RudderStackAI.StartInteraction(new() { UserId = "u" });
        clock.Advance(TimeSpan.FromSeconds(1));
        var folded = new LlmCall { Provider = "openai", Model = "m", ResponseId = "r9", StartedAt = start };

        interaction.RecordCall(new LlmCall { Provider = "openai", Model = "a" });
        if (twin) interaction.RecordCall(folded with { Integration = "tracing" });
        interaction.RecordCall(folded with { FirstTokenAt = start.AddMilliseconds(200) });
        interaction.End();

        Assert.Equal(2L, (long?)recorder.Response()["llm_call_count"]);
        Assert.Equal(200L, (long?)recorder.Response()["time_to_first_token_ms"]);
    }

    [Fact]
    public void RecordCall_CallIndex_CountsAggregatedCallsAcrossPause()
    {
        var recorder = Captured.Configure(o => o.EmitLlmCalls = true);
        var interaction = RudderStackAI.StartInteraction(new() { UserId = "u" });

        interaction.RecordCall(new LlmCall { Provider = "openai", Model = "m" });
        interaction.RecordCall(new LlmCall { Provider = "openai", Model = "m", CallCount = 2 });
        interaction.RecordCall(new LlmCall { Provider = "openai", Model = "m" });
        interaction.End(new EndOptions { Status = "paused" });
        interaction.RecordCall(new LlmCall { Provider = "openai", Model = "m" });
        interaction.End();

        Assert.Equal([1L, 2L, 4L, 5L], recorder.Named("ai_llm_response_received").Select(p => (long)p["call_index"]!));
    }

    [Fact]
    public void RecordCall_WrapperAndSpanTwins_OneCallWithWrapperUsage()
    {
        var recorder = Captured.Configure();
        var start = DateTimeOffset.FromUnixTimeSeconds(1_700_000_000);
        var span = new LlmCall { Provider = "openai", Model = "m", InputTokens = 100, OutputTokens = 50, StartedAt = start, EndedAt = start.AddSeconds(2), Integration = "tracing" };
        var wrapper = new LlmCall { Provider = "openai", Model = "m", InputTokens = 10, OutputTokens = 5, StartedAt = start, EndedAt = start.AddSeconds(2) };

        Assert.Equal([true, true], Answer(span, wrapper));
        Assert.Equal([true, false], Answer(wrapper, span));

        var answers = recorder.Named("ai_response_received");
        Assert.All(answers, p =>
        {
            Assert.Equal(1, (long)p["llm_call_count"]!);
            Assert.Equal(10, (long)p["total_input_tokens"]!);
            Assert.Equal(5, (long)p["total_output_tokens"]!);
        });

        static bool[] Answer(LlmCall first, LlmCall second)
        {
            var interaction = RudderStackAI.StartInteraction(new() { UserId = "u" });
            bool[] recorded = [interaction.RecordCall(first), interaction.RecordCall(second)];
            interaction.End();
            return recorded;
        }
    }

    [Fact]
    public void ResponseStatus_FollowsTheLastCall()
    {
        var recorder = Captured.Configure();

        Answer(new LlmCall { Provider = "openai", Model = "m", ErrorType = "timeout" }, new LlmCall { Provider = "openai", Model = "m" });
        Answer(new LlmCall { Provider = "openai", Model = "m" }, new LlmCall { Provider = "openai", Model = "m", ErrorType = "rate_limit" });
        Answer(new LlmCall { Provider = "openai", Model = "m" }, new LlmCall { Provider = "openai", Model = "m", FinishReason = "length" });

        var answers = recorder.Named("ai_response_received");
        Assert.Equal(["success", "error", "incomplete"], answers.Select(p => (string?)p["response_status"]));
        Assert.Equal([null, "rate_limit", "length"], answers.Select(p => (string?)p["error_type"]));

        static void Answer(LlmCall first, LlmCall last)
        {
            var interaction = RudderStackAI.StartInteraction(new() { UserId = "u" });
            interaction.RecordCall(first);
            interaction.RecordCall(last);
            interaction.End();
        }
    }

    // --- carried from earlier tasks

    [Fact]
    public void CallContent_SecretInMessages_Masked()
    {
        var recorder = Captured.Configure(o =>
        {
            o.EmitLlmCalls = true;
            o.CaptureContent = CaptureContentPolicy.All;
        });
        var interaction = RudderStackAI.StartInteraction(new() { UserId = "u" });

        interaction.RecordCall(new LlmCall
        {
            Provider = "openai",
            Model = "m",
            InputMessages = new[] { UserMessage("mail alice@example.com") },
            OutputText = "wrote to alice@example.com",
        });
        interaction.End();

        var call = Assert.Single(recorder.Named("ai_llm_response_received"));
        Assert.Equal("mail [email]", (string?)call["input_messages"]![0]!["parts"]![0]!["content"]);
        Assert.Equal("wrote to [email]", (string?)call["output_text"]);
    }

    // Presigned media URLs carry credentials in the query string: uri parts are sent without it and the fragment. The cut
    // follows masking, so a masked value that spans the ? stays masked.
    [Fact]
    public void CallContent_UriParts_LoseQueryStringAndFragment()
    {
        var recorder = Captured.Configure(o =>
        {
            o.EmitLlmCalls = true;
            o.CaptureContent = CaptureContentPolicy.All;
        });
        var interaction = RudderStackAI.StartInteraction(new() { UserId = "u" });

        interaction.RecordCall(new LlmCall
        {
            Provider = "openai",
            Model = "m",
            InputMessages = JsonNode.Parse("""
                [{"role":"user","parts":[
                  {"type":"uri","modality":"image","uri":"https://bucket.s3.amazonaws.com/a.png?X-Amz-Algorithm=AWS4-HMAC-SHA256&X-Amz-Credential=SECRETCRED&X-Amz-Signature=SECRETSIG"},
                  {"type":"uri","modality":"document","uri":"https://acct.blob.core.windows.net/c/doc.pdf?sv=2025-01-05&sp=r&sig=SECRETSIG#page=2","mime_type":"application/pdf"},
                  {"type":"uri","modality":"video","uri":"gs://b/v.mp4#t=10"},
                  {"type":"uri","modality":"image","uri":"DATA:image/png;base64,SECRETSIG"},
                  {"type":"uri","modality":"image","uri":"https://u:pa?ss@h/a.png"},
                  {"type":"uri","modality":"image","uri":"https://example.com/password=abc?x"},
                  {"type":"uri","modality":"image","uri":"https://example.com/password=abc?x=1&sig=SECRETSIG"},
                  {"type":"uri","modality":"image","uri":"https://example.com/password=abcd?x&sig=SECRETSIG"}]}]
                """),
        });
        interaction.End();

        var sent = string.Join(",", recorder.Tracks.Select(t => t.ToJsonString()));
        foreach (var leaked in new[] { "SECRET", "X-Amz", "sig=" }) Assert.DoesNotContain(leaked, sent, StringComparison.Ordinal);
        var call = Assert.Single(recorder.Named("ai_llm_response_received"));
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse("""
            [{"role":"user","parts":[
              {"type":"uri","modality":"image","uri":"https://bucket.s3.amazonaws.com/a.png"},
              {"type":"uri","modality":"document","uri":"https://acct.blob.core.windows.net/c/doc.pdf","mime_type":"application/pdf"},
              {"type":"uri","modality":"video","uri":"gs://b/v.mp4"},
              {"type":"blob","modality":"image","mime_type":"image/png"},
              {"type":"uri","modality":"image","uri":"[secret]"},
              {"type":"uri","modality":"image","uri":"[secret]"},
              {"type":"uri","modality":"image","uri":"[secret]"},
              {"type":"uri","modality":"image","uri":"[secret]"}]}]
            """), call["input_messages"]), call["input_messages"]!.ToJsonString());
    }

    [Fact]
    public void CallContent_UriPartCut_WhenRedactHookChangesType()
    {
        var recorder = Captured.Configure(o =>
        {
            o.EmitLlmCalls = true;
            o.CaptureContent = CaptureContentPolicy.All;
            o.RedactHook = text => text == "uri" ? "link" : text;
        });
        var interaction = RudderStackAI.StartInteraction(new() { UserId = "u" });

        interaction.RecordCall(new LlmCall
        {
            Provider = "openai",
            Model = "m",
            InputMessages = JsonNode.Parse("""
                [{"role":"user","parts":[{"type":"uri","modality":"image","uri":"https://bucket.s3.amazonaws.com/a.png?X-Amz-Signature=SECRETSIG"}]}]
                """),
        });
        interaction.End();

        var call = Assert.Single(recorder.Named("ai_llm_response_received"));
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse("""
            [{"role":"user","parts":[{"type":"link","modality":"image","uri":"https://bucket.s3.amazonaws.com/a.png"}]}]
            """), call["input_messages"]), call["input_messages"]!.ToJsonString());
    }

    [Fact]
    public void CallContent_RedactHookSeesNoPieceOfAValueTheBuiltInPatternsHide()
    {
        var seen = new List<string>();
        var recorder = Captured.Configure(o =>
        {
            o.EmitLlmCalls = true;
            o.CaptureContent = CaptureContentPolicy.All;
            o.RedactHook = text =>
            {
                if (text.StartsWith("https:", StringComparison.Ordinal) || text.StartsWith('?')) seen.Add(text);
                return text;
            };
        });
        var interaction = RudderStackAI.StartInteraction(new() { UserId = "u" });

        interaction.RecordCall(new LlmCall
        {
            Provider = "openai",
            Model = "m",
            InputMessages = JsonNode.Parse("""
                [{"role":"user","parts":[
                  {"type":"uri","modality":"image","uri":"https://u:pa?ss@h/a.png"},
                  {"type":"uri","modality":"image","uri":"https://example.com/password=abc?x"},
                  {"type":"uri","modality":"image","uri":"https://example.com/password=abc?x=1&sig=SECRETSIG"},
                  {"type":"uri","modality":"image","uri":"https://example.com/password=abcd?x&sig=SECRETSIG"}]}]
                """),
        });
        interaction.End();

        Assert.Single(recorder.Named("ai_llm_response_received"));
        Assert.Equal(
            [
                "https://u:[secret]@h/a.png",
                "https://example.com/password=[secret]",
                "https://example.com/password=[secret]&sig=SECRETSIG",
                "https://example.com/password=[secret]&sig=SECRETSIG",
            ],
            seen);
    }

    [Fact]
    public void CallContent_UriMaskedWhole_WhenHookTokenMatchesRawText()
    {
        var recorder = Captured.Configure(o =>
        {
            o.EmitLlmCalls = true;
            o.CaptureContent = CaptureContentPolicy.All;
            o.RedactHook = text => text.Replace("[secret]", "abc?MASKED", StringComparison.Ordinal);
        });
        var interaction = RudderStackAI.StartInteraction(new() { UserId = "u" });

        interaction.RecordCall(new LlmCall
        {
            Provider = "openai",
            Model = "m",
            InputMessages = JsonNode.Parse("""
                [{"role":"user","parts":[{"type":"uri","modality":"image","uri":"https://u:abc?tail@h/a.png"}]}]
                """),
        });
        interaction.End();

        var call = Assert.Single(recorder.Named("ai_llm_response_received"));
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse("""
            [{"role":"user","parts":[{"type":"uri","modality":"image","uri":"[secret]"}]}]
            """), call["input_messages"]), call["input_messages"]!.ToJsonString());
    }

    [Fact]
    public void CallContent_HookWithholdsUriBeforeQuery_FieldDropped()
    {
        var recorder = Captured.Configure(o =>
        {
            o.EmitLlmCalls = true;
            o.CaptureContent = CaptureContentPolicy.All;
            o.RedactHook = text => text == "https://example.com/a.png" ? throw new InvalidOperationException("withheld") : text;
        });
        var interaction = RudderStackAI.StartInteraction(new() { UserId = "u" });

        interaction.RecordCall(new LlmCall
        {
            Provider = "openai",
            Model = "m",
            OutputText = "kept",
            InputMessages = JsonNode.Parse("""
                [{"role":"user","parts":[{"type":"uri","modality":"image","uri":"https://example.com/a.png?sig=SECRETSIG"}]}]
                """),
        });
        interaction.End();

        var call = Assert.Single(recorder.Named("ai_llm_response_received"));
        Assert.False(call.ContainsKey("input_messages"));
        Assert.Equal("kept", (string?)call["output_text"]);
    }

    [Fact]
    public void CallContent_MaskingWithholds_FieldDropped()
    {
        var recorder = Captured.Configure(o =>
        {
            o.EmitLlmCalls = true;
            o.CaptureContent = CaptureContentPolicy.All;
            o.RedactHook = s => s.Contains("secret", StringComparison.Ordinal) ? null! : s;
        });
        var interaction = RudderStackAI.StartInteraction(new() { UserId = "u" });

        interaction.RecordCall(new LlmCall
        {
            Provider = "openai",
            Model = "m",
            InputMessages = new[] { UserMessage("fine"), UserMessage("a secret") },
            OutputText = "ok",
        });
        interaction.End();

        var call = Assert.Single(recorder.Named("ai_llm_response_received"));
        Assert.False(call.ContainsKey("input_messages"));
        Assert.False(call.ContainsKey("input_truncated"));
        Assert.Equal("ok", (string?)call["output_text"]);
    }

    [Fact]
    public void CallContent_CaptureOff_NeverBuilt()
    {
        var recorder = Captured.Configure(o => o.EmitLlmCalls = true);
        var interaction = RudderStackAI.StartInteraction(new() { UserId = "u" });
        var counted = new Counted();

        interaction.RecordCall(new LlmCall { Provider = "openai", Model = "m", InputMessages = counted, OutputToolCalls = counted });
        interaction.End();

        Assert.Equal(0, counted.Writes);
        Assert.False(Assert.Single(recorder.Named("ai_llm_response_received")).ContainsKey("input_messages"));
    }

    [Fact]
    public void Event_SharedValueInContextAndProperties_ReadOnce()
    {
        var recorder = Captured.Configure();
        var counted = new Counted();
        var interaction = RudderStackAI.StartInteraction(new()
        {
            UserId = "u",
            Trigger = "system",
            Context = new Dictionary<string, object?> { ["shared"] = counted },
        });

        interaction.End(new EndOptions { ExtraProperties = new Dictionary<string, object?> { ["shared"] = counted } });

        Assert.Equal(1, counted.Writes);
        var track = Assert.Single(recorder.Tracks);
        Assert.Equal(1, (long)track["context"]!["shared"]!["n"]!);
        Assert.Equal(1, (long)track["properties"]!["shared"]!["n"]!);
    }

    [Fact]
    public void Context_JsonNodeValues_SerialisedAsPlainJson()
    {
        var recorder = Captured.Configure();
        var interaction = RudderStackAI.StartInteraction(new()
        {
            UserId = "u",
            Trigger = "system",
            Context = new Dictionary<string, object?> { ["app"] = JsonNode.Parse("""{"build":"7","tags":[1,true]}"""), ["el"] = JsonDocument.Parse("[1]").RootElement },
        });

        interaction.End();

        var context = Assert.Single(recorder.Tracks)["context"]!;
        Assert.Equal("""{"build":"7","tags":[1,true]}""", context["app"]!.ToJsonString());
        Assert.Equal("[1]", context["el"]!.ToJsonString());
    }

    [Fact]
    public void Event_NonFiniteNumber_SentAsNull()
    {
        var recorder = Captured.Configure();
        var interaction = RudderStackAI.StartInteraction(new()
        {
            UserId = "u",
            Trigger = "system",
            Context = new Dictionary<string, object?> { ["nan"] = double.NaN },
        });

        interaction.End(new EndOptions { ExtraProperties = new Dictionary<string, object?> { ["inf"] = double.PositiveInfinity, ["ok"] = 1.5 } });

        var track = Assert.Single(recorder.Tracks);
        Assert.Equal(JsonValueKind.Null, JsonSerializer.SerializeToElement(track["properties"]!["inf"]).ValueKind);
        Assert.True(track["properties"]!.AsObject().ContainsKey("inf"));
        Assert.Equal(1.5, (double)track["properties"]!["ok"]!);
        Assert.True(track["context"]!.AsObject().ContainsKey("nan"));
        Assert.Null(track["context"]!["nan"]);
    }

    // TrackAction (a later task) resolves identity like this: the interaction's own setting sits between the call and the config.
    [Fact]
    public async Task TrackAction_InsideInteraction_IdentityFromCookiesFollowsInteraction()
    {
        Captured.Configure();

        var inside = await RudderStackAI.RunInteractionAsync(
            new() { IdentityFromCookies = false },
            _ => Task.FromResult(IdentityResolver.Resolve(new IdentityInputs { CookieHeader = UserCookie }, RudderStackAI.CurrentContext)));
        var explicitOn = await RudderStackAI.RunInteractionAsync(
            new() { IdentityFromCookies = false },
            _ => Task.FromResult(IdentityResolver.Resolve(new IdentityInputs { CookieHeader = UserCookie, IdentityFromCookies = true }, RudderStackAI.CurrentContext)));

        Assert.Null(inside.UserId);
        Assert.Equal("usér_42 ✓", explicitOn.UserId);
    }

    private static object UserMessage(string text) => new { role = "user", parts = new[] { new { type = "text", content = text } } };

    // From another thread: Monitor is reentrant, so only another thread shows a lock held around app code.
    private static void RecordToolFromAnotherThread(Interaction interaction, string id) =>
        Task.Run(() => interaction.RecordToolCall(new ToolCall { Id = id, Name = "lookup" })).Wait();

    [JsonConverter(typeof(ReentrantConverter))]
    private sealed class Reentrant(Interaction interaction)
    {
        public Interaction Interaction { get; } = interaction;
    }

    private sealed class ReentrantConverter : JsonConverter<Reentrant>
    {
        public override Reentrant Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) => throw new NotSupportedException();

        public override void Write(Utf8JsonWriter writer, Reentrant value, JsonSerializerOptions options)
        {
            RecordToolFromAnotherThread(value.Interaction, "t2");
            writer.WriteStringValue("r");
        }
    }

    private sealed class FailingClock : TimeProvider
    {
        private int failures = 1;

        public override DateTimeOffset GetUtcNow() =>
            Interlocked.Exchange(ref failures, 0) == 1 ? throw new InvalidOperationException("clock failed") : base.GetUtcNow();
    }

    [JsonConverter(typeof(CountedConverter))]
    private sealed class Counted
    {
        public int Writes { get; set; }
    }

    private sealed class CountedConverter : JsonConverter<Counted>
    {
        public override Counted Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) => throw new NotSupportedException();

        public override void Write(Utf8JsonWriter writer, Counted value, JsonSerializerOptions options)
        {
            value.Writes++;
            writer.WriteStartObject();
            writer.WriteNumber("n", value.Writes);
            writer.WriteEndObject();
        }
    }
}
