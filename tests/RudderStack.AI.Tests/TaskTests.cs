using Microsoft.Extensions.Time.Testing;
using RudderStack.AI.Testing;
using Xunit;

namespace RudderStack.AI.Tests;

public sealed class TaskTests : IDisposable
{
    private readonly List<(Exception Error, ErrorInfo Info)> errors = [];

    public TaskTests()
    {
        RudderStackAI.ResetForTests();
        Warnings.Sink = _ => { };
    }

    public void Dispose() => RudderStackAI.ResetForTests();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private Recorder Configure(Action<AIOptions>? configure = null) => Captured.Configure(o =>
    {
        o.OnError = (e, i) =>
        {
            lock (errors) errors.Add((e, i));
        };
        configure?.Invoke(o);
    });

    private static System.Text.Json.Nodes.JsonObject Track(Recorder r, string name) =>
        Assert.Single(r.Tracks, t => (string?)t["event"] == name);

    [Fact]
    public async Task Task_ChainedToCurrentInteraction()
    {
        var recorder = Configure();
        string? outerId = null;

        await RudderStackAI.RunInteractionAsync(new() { UserId = "u1", ConversationId = "conv_chat" }, async outer =>
        {
            outerId = outer.Id;
            await RudderStackAI.RunTaskAsync("summarise", new() { OnBehalfOf = "u1" }, _ => Task.CompletedTask);
        });

        var task = recorder.Tracks.Single(t => (string?)t["properties"]!["task_name"] == "summarise" && (string?)t["event"] == "ai_response_received");
        var p = task["properties"]!;
        Assert.Equal(outerId, (string?)p["parent_interaction_id"]);
        Assert.Equal("conv_chat", (string?)p["conversation_id"]);
        Assert.Equal("agent", (string?)p["trigger_source"]);
        Assert.Equal("system", (string?)p["trigger"]);
        Assert.Equal("u1", (string?)p["on_behalf_of"]);
        Assert.False(RudderStackAI.CurrentInteraction is not null);
    }

    [Fact]
    public async Task Task_NeverInheritsUserIdentity()
    {
        var recorder = Configure();
        var before = new AIContextValues { UserId = "ctx_user", ConversationId = "ctx_conv", AccountId = "acct" };
        AIContextValues? inside = null;

        using (RudderStackAI.UseContext(before))
        {
            await RudderStackAI.RunTaskAsync("job", new(), _ =>
            {
                inside = RudderStackAI.CurrentContext;
                return Task.CompletedTask;
            });
            Assert.Equal("ctx_user", RudderStackAI.CurrentContext!.UserId);
            Assert.Equal("ctx_conv", RudderStackAI.CurrentContext.ConversationId);
        }

        var response = Track(recorder, "ai_response_received");
        Assert.Equal("ai_system", (string?)response["anonymousId"]);
        Assert.Null(response["userId"]);
        Assert.NotEqual("ctx_conv", (string?)response["properties"]!["conversation_id"]);
        Assert.Equal("acct", (string?)response["properties"]!["account_id"]);
        // The task's own scope: no inherited actor, restored when it ends.
        Assert.Null(inside!.UserId);
        Assert.Null(inside.ConversationId);
        Assert.Equal("acct", inside.AccountId);
    }

    [Fact]
    public async Task Task_CurrentContext_IsRestoredWhenItEnds()
    {
        Configure();
        Assert.Null(RudderStackAI.CurrentContext);

        await RudderStackAI.RunTaskAsync("job", new() { AgentVersion = "v2" }, _ =>
        {
            Assert.Equal("v2", RudderStackAI.CurrentContext!.AgentVersion);
            return Task.CompletedTask;
        });

        Assert.Null(RudderStackAI.CurrentContext);
    }

    [Fact]
    public async Task Task_EmitTaskStarted_SentBeforeTheWorkAndNotOnResume()
    {
        var recorder = Configure(o => o.EmitTaskStarted = true);
        Interaction? task = null;

        await RudderStackAI.RunTaskAsync("loop", new() { ConversationId = "c" }, i =>
        {
            task = i;
            return Task.CompletedTask;
        });

        Assert.Equal(["ai_task_started", "ai_response_received"], recorder.Tracks.Select(t => (string?)t["event"]));
        var started = Track(recorder, "ai_task_started")["properties"]!;
        Assert.Equal(task!.Id, (string?)started["interaction_id"]);
        Assert.Equal("loop", (string?)started["task_name"]);
        Assert.Null(started["trigger"]);
    }

    [Fact]
    public async Task ToolBreakdown_TaskOptIn_OverridesGlobalOff()
    {
        var recorder = Configure(o => o.ToolBreakdown = false);

        await RudderStackAI.RunTaskAsync("refund-sweep", new() { ToolBreakdown = true }, i =>
        {
            i.RecordCall(new LlmCall { Provider = "anthropic", Model = "claude-haiku-4-5", InputTokens = 25, OutputTokens = 12 });
            i.RecordToolCall(new ToolCall { Id = "t1", Name = "lookup_order" });
            return Task.CompletedTask;
        });

        var breakdown = Assert.IsType<System.Text.Json.Nodes.JsonArray>(Track(recorder, "ai_response_received")["properties"]!["tool_breakdown"]);
        var entry = Assert.Single(breakdown)!;
        Assert.Equal("lookup_order", (string?)entry["tool_name"]);
        Assert.Equal(1, (long)entry["call_count"]!);
    }

    [Fact]
    public async Task ToolEvents_InTask_CarriesTaskEnvelope()
    {
        var recorder = Configure(o => o.EventRules = new Dictionary<string, ToolEventRule> { ["refund"] = "refund_issued" });

        await RudderStackAI.RunTaskAsync(
            "refund-sweep",
            new() { AccountId = "acct_1", OnBehalfOf = "owner_1", ParentInteractionId = "upstream_run_1" },
            i =>
            {
                i.RecordCall(new LlmCall { Provider = "anthropic", Model = "claude-haiku-4-5", InputTokens = 25, OutputTokens = 12 });
                i.RecordToolCall(new ToolCall { Id = "toolu_1", Name = "refund" });
                return Task.CompletedTask;
            });

        var declared = Track(recorder, "refund_issued");
        Assert.Equal("ai_system", (string?)declared["anonymousId"]);
        var p = declared["properties"]!;
        Assert.Equal("system", (string?)p["trigger"]);
        Assert.Equal("refund-sweep", (string?)p["task_name"]);
        Assert.Equal("agent", (string?)p["trigger_source"]);
        Assert.Equal("upstream_run_1", (string?)p["parent_interaction_id"]);
        Assert.Equal("owner_1", (string?)p["on_behalf_of"]);
    }

    [Fact]
    public async Task RunTask_SentinelAfterProviderFailure_KeepsProviderErrorType()
    {
        var recorder = Configure();
        var sentinel = new InvalidOperationException("no result");

        var thrown = await Assert.ThrowsAsync<InvalidOperationException>(() => RudderStackAI.RunTaskAsync<int>("job", new(), i =>
        {
            i.RecordCall(new LlmCall { Provider = "openai", Model = "m", ErrorType = "rate_limit" });
            throw sentinel;
        }));

        Assert.Same(sentinel, thrown);
        var p = Track(recorder, "ai_response_received")["properties"]!;
        Assert.Equal("error", (string?)p["response_status"]);
        Assert.Equal("rate_limit", (string?)p["error_type"]);
    }

    [Fact]
    public async Task RunTask_TopLevel_UnrelatedPendingWorkAndClientsDoNotBlockIt()
    {
        var clock = new FakeTimeProvider();
        RudderStackAI.Clock = clock;
        var client = new TestClient();
        Configure(o => o.Analytics = client);
        // Another request's work still running, and a client the task never used: neither is waited on or flushed.
        FlushCoordinator.TrackPending(new TaskCompletionSource().Task);
        var unrelated = new TestClient();
        FlushCoordinator.Remember(unrelated);

        var result = await RudderStackAI.RunTaskAsync("job", new(), _ => Task.FromResult(42)).WaitAsync(TimeSpan.FromSeconds(10), Ct);

        Assert.Equal(42, result);
        Assert.Equal(1, client.Flushes);
        Assert.Equal(0, unrelated.Flushes);
        Assert.Empty(errors);
    }

    [Fact]
    public async Task RunTask_TopLevel_OwnSlowClassificationSpendsTheTwoSecondBudget()
    {
        var clock = new FakeTimeProvider();
        RudderStackAI.Clock = clock;
        var client = new TestClient();
        var release = new TaskCompletionSource<ClassifyResult?>();
        Configure(o =>
        {
            o.Analytics = client;
            o.Classifier = new ClassifierOptions { Classify = (_, _) => release.Task, Intents = ["order_status"] };
        });

        var run = RudderStackAI.RunTaskAsync(
            "job",
            new() { Classify = true },
            task =>
            {
                task.End(new EndOptions { ResponseText = "done" });
                return Task.FromResult(42);
            });
        await Task.Delay(100, Ct);
        Assert.False(run.IsCompleted);
        clock.Advance(TimeSpan.FromMilliseconds(1999));
        await Task.Delay(100, Ct);
        Assert.False(run.IsCompleted);
        clock.Advance(TimeSpan.FromMilliseconds(2));

        Assert.Equal(42, await run.WaitAsync(TimeSpan.FromSeconds(10), Ct));
        Assert.Equal(0, client.Flushes);
        var (error, info) = Assert.Single(errors);
        Assert.Equal(new ErrorInfo(ErrorKind.FlushTimeout, "RunTaskAsync", null), info);
        Assert.Equal(ErrorKind.FlushTimeout, Assert.IsType<RudderStackAIException>(error).Kind);
        release.TrySetResult(null);
    }

    [Fact]
    public async Task RunTask_TopLevel_FlushesAndKeepsItsResultWhenFlushFails()
    {
        var boom = new InvalidOperationException("data plane said no");
        var client = new TestClient { OnFlush = () => throw boom };
        Configure(o => o.Analytics = client);

        var result = await RudderStackAI.RunTaskAsync("job", new(), _ => Task.FromResult("done"));

        Assert.Equal("done", result);
        Assert.Equal(1, client.Flushes);
        var (error, info) = Assert.Single(errors);
        Assert.Equal(ErrorKind.FlushFailed, info.Kind);
        Assert.Same(boom, error);
    }

    [Fact]
    public async Task RunTask_ChainedToInteraction_DoesNotFlush()
    {
        var client = new TestClient();
        Configure(o => o.Analytics = client);

        await RudderStackAI.RunInteractionAsync(new() { UserId = "u" }, async _ =>
        {
            await RudderStackAI.RunTaskAsync("sub-agent", new(), _ => Task.CompletedTask);
            Assert.Equal(0, client.Flushes);
        });
        Assert.Equal(0, client.Flushes);

        // Detached from the interaction it runs in, it flushes like a top-level task.
        await RudderStackAI.RunInteractionAsync(new() { UserId = "u" }, _ =>
            RudderStackAI.RunTaskAsync("detached", new() { Detached = true }, _ => Task.CompletedTask));
        Assert.Equal(1, client.Flushes);
    }
}
