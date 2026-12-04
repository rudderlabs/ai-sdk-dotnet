using System.Text.Json;
using System.Text.Json.Nodes;
using RudderStack.AI.Testing;
using Xunit;

namespace RudderStack.AI.Tests;

public sealed class ToolEventRulesTests : IDisposable
{
    private readonly List<string> warnings = [];
    private readonly List<(Exception Error, ErrorInfo Info)> errors = [];

    public ToolEventRulesTests()
    {
        RudderStackAI.ResetForTests();
        Warnings.Sink = warnings.Add;
    }

    public void Dispose() => RudderStackAI.ResetForTests();

    [Fact]
    public void ToolEventRules_DeclaredEventEmitted()
    {
        var recorder = Rules(new() { ["lookup"] = "looked_up" });
        var interaction = Start();

        interaction.RecordToolCall(new ToolCall { Id = "t1", Name = "lookup", Arguments = new { q = 1 } });
        Assert.Empty(recorder.Named("looked_up")); // waits for its outcome
        interaction.RecordToolResult(new ToolResult { Id = "t1", Error = false, DurationMs = 12.4, Result = "r" });
        interaction.RecordToolCall(new ToolCall { Id = "t2", Name = "lookup" });
        interaction.End();

        var events = recorder.Named("looked_up");
        Assert.Equal(2, events.Count);
        Assert.Equal("lookup", (string?)events[0]["tool_name"]);
        Assert.Equal("t1", (string?)events[0]["tool_call_id"]);
        Assert.Equal("success", (string?)events[0]["tool_status"]);
        Assert.Equal(12, (long)events[0]["tool_duration_ms"]!);
        Assert.Equal(1, (long)events[0]["result_size_bytes"]!); // a string as is
        Assert.Equal("user", (string?)events[0]["trigger"]);
        Assert.Equal(interaction.Id, (string?)events[0]["interaction_id"]);
        Assert.Equal("unknown", (string?)events[1]["tool_status"]); // never settled: sent at the end
        Assert.False(events[1].ContainsKey("tool_duration_ms"));
    }

    [Fact]
    public void Interaction_ReentrantRecordToolCall_DeclaredEventSentOnce()
    {
        Interaction? interaction = null;
        var runs = 0;
        var recorder = Rules(new()
        {
            ["lookup"] = new("looked_up")
            {
                Properties = (_, _) =>
                {
                    runs++;
                    interaction!.RecordToolCall(new ToolCall { Id = "t1", Name = "lookup", Error = false });
                    interaction.RecordToolResult(new ToolResult { Id = "t1", Error = false });
                    return new Dictionary<string, object?> { ["k"] = "v" };
                },
            },
        });
        interaction = Start();

        interaction.RecordToolCall(new ToolCall { Id = "t1", Name = "lookup", Error = false });
        interaction.End();

        Assert.Equal(1, runs);
        Assert.Equal("v", (string?)Assert.Single(recorder.Named("looked_up"))["k"]);
        Assert.Equal(1, (long)recorder.Response()["tool_call_count"]!);
    }

    [Fact]
    public async Task Interaction_ReentrantRecordToolCallFromAnotherThread_DeclaredEventSentOnce()
    {
        Interaction? interaction = null;
        var runs = 0;
        var recorder = Rules(new()
        {
            ["lookup"] = new("looked_up")
            {
                Properties = (_, _) =>
                {
                    Interlocked.Increment(ref runs);
                    RecordFromAnotherThread(interaction!);
                    return new Dictionary<string, object?> { ["k"] = "v" };
                },
            },
        });
        interaction = Start();

        await Task.Run(() => interaction.RecordToolCall(new ToolCall { Id = "t1", Name = "lookup", Error = false }), TestContext.Current.CancellationToken)
            .WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        interaction.End();

        Assert.Equal(1, runs);
        Assert.Equal("v", (string?)Assert.Single(recorder.Named("looked_up"))["k"]);
        Assert.Equal(1, (long)recorder.Response()["tool_call_count"]!);
    }

    [Fact]
    public async Task End_WhileAnotherThreadDrains_FlushWaitsForEveryEvent()
    {
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var recorder = Rules(new()
        {
            ["lookup"] = new("looked_up")
            {
                When = (_, _) =>
                {
                    entered.Set();
                    release.Wait();
                    return true;
                },
            },
        });
        var interaction = Start();
        var token = TestContext.Current.CancellationToken;

        var drainer = Task.Run(() => interaction.RecordToolCall(new ToolCall { Id = "t1", Name = "lookup", Error = false }), token);
        Task<bool> flush;
        try
        {
            entered.Wait(token);
            await Task.Run(() => interaction.End(), token);
            flush = RudderStackAI.FlushAsync(ct: token);
            // Still waiting on the blocked drainer, which holds the tool event and the answer.
            Assert.NotSame(flush, await Task.WhenAny(flush, Task.Delay(TimeSpan.FromMilliseconds(300), token)));
        }
        finally
        {
            release.Set();
        }

        Assert.True(await flush);
        Assert.Single(recorder.Named("looked_up"));
        Assert.Equal(1, (long)recorder.Response()["tool_call_count"]!);
        await drainer;
    }

    [Fact]
    public void ToolBreakdown_OffByDefault_NothingOnWire()
    {
        var recorder = Captured.Configure();
        var interaction = Start();

        interaction.RecordToolCall(new ToolCall { Id = "t1", Name = "lookup", Error = false });
        interaction.End(new EndOptions { ExtraProperties = new Dictionary<string, object?> { ["tool_breakdown"] = "mine", ["toolBreakdown"] = "mine" } });

        var p = recorder.Response();
        Assert.Equal(1, (long)p["tool_call_count"]!);
        Assert.False(p.ContainsKey("tool_breakdown"));
        Assert.False(p.ContainsKey("toolBreakdown"));
    }

    [Fact]
    public void ToolBreakdown_InteractionOptOut_OverridesGlobalOn()
    {
        var recorder = Captured.Configure(o => o.ToolBreakdown = true);

        var off = RudderStackAI.StartInteraction(new() { UserId = "u", ToolBreakdown = false });
        off.RecordToolCall(new ToolCall { Name = "lookup" });
        off.End();
        var on = RudderStackAI.StartInteraction(new() { UserId = "u" });
        on.RecordToolCall(new ToolCall { Name = "lookup" });
        on.End();
        RudderStackAI.Configure(o => o.ToolBreakdown = false);
        var optIn = RudderStackAI.StartInteraction(new() { UserId = "u", ToolBreakdown = true });
        optIn.RecordToolCall(new ToolCall { Name = "lookup" });
        optIn.End();

        var answers = recorder.Named("ai_response_received");
        Assert.Equal([false, true, true], answers.Select(p => p.ContainsKey("tool_breakdown")));
    }

    [Fact]
    public void ToolBreakdown_ErrorCountOnlyForKnownFailures()
    {
        var recorder = Captured.Configure(o => o.ToolBreakdown = true);
        var interaction = Start();

        interaction.RecordToolCall(new ToolCall { Id = "a1", Name = "a", Error = true, ErrorType = "timeout" });
        interaction.RecordToolCall(new ToolCall { Id = "a2", Name = "a" });
        interaction.RecordToolCall(new ToolCall { Id = "b1", Name = "b" });
        interaction.End();

        var groups = Breakdown(recorder);
        Assert.Equal(1, (long)groups["a"]["error_count"]!);
        Assert.Equal("""{"timeout":1}""", groups["a"]["error_types"]!.ToJsonString());
        Assert.False(groups["b"].ContainsKey("error_count"));
        Assert.False(groups["b"].ContainsKey("error_types"));
    }

    // Node and the spec (FIXTURE-FORMAT.md): duration_ms sums the measured calls, measured_count says how many of
    // call_count were, max_duration_ms is the longest; a group with none measured has neither.
    [Fact]
    public void ToolBreakdown_DurationSumsMeasuredCalls()
    {
        var recorder = Captured.Configure(o => o.ToolBreakdown = true);
        var interaction = Start();

        interaction.RecordToolCall(new ToolCall { Id = "a1", Name = "a", Error = false, DurationMs = 100 });
        interaction.RecordToolCall(new ToolCall { Id = "a2", Name = "a", Error = false, DurationMs = 300 });
        interaction.RecordToolCall(new ToolCall { Id = "b1", Name = "b", Error = false, DurationMs = 50 });
        interaction.RecordToolCall(new ToolCall { Id = "b2", Name = "b", Error = false });
        interaction.RecordToolCall(new ToolCall { Id = "c1", Name = "c", Error = false });
        interaction.End();

        var groups = Breakdown(recorder);
        Assert.Equal((400L, 2L, 300L), Durations(groups["a"]));
        Assert.Equal((50L, 1L, 50L), Durations(groups["b"]));
        Assert.Equal(2, (long)groups["b"]["call_count"]!);
        Assert.False(groups["c"].ContainsKey("duration_ms"));
        Assert.False(groups["c"].ContainsKey("measured_count"));

        static (long, long, long) Durations(JsonObject g) => ((long)g["duration_ms"]!, (long)g["measured_count"]!, (long)g["max_duration_ms"]!);
    }

    [Fact]
    public void ToolBreakdown_SameToolCallId_CountedOnce()
    {
        var recorder = Captured.Configure(o => o.ToolBreakdown = true);
        var interaction = Start();

        interaction.RecordToolCall(new ToolCall { Id = "t1", Name = "lookup" });
        interaction.RecordToolCall(new ToolCall { Id = "t1", Name = "lookup", Error = true, ErrorType = "timeout" });
        interaction.RecordToolResult(new ToolResult { Id = "t1", Error = true, ErrorType = "timeout", DurationMs = 5 });
        interaction.End();

        var p = recorder.Response();
        Assert.Equal(1, (long)p["tool_call_count"]!);
        var group = Assert.Single(p["tool_breakdown"]!.AsArray())!;
        Assert.Equal(1, (long)group["call_count"]!);
        Assert.Equal(1, (long)group["error_count"]!);
    }

    [Fact]
    public void ToolEvents_WhenFalseOrThrows_SendsNothing()
    {
        var recorder = Rules(new()
        {
            ["skip"] = new("skipped") { When = (_, _) => false },
            ["boom"] = new("boomed") { When = (_, _) => throw new InvalidOperationException("when failed") },
        });
        var interaction = Start();

        interaction.RecordToolCall(new ToolCall { Id = "s", Name = "skip", Error = false });
        interaction.RecordToolCall(new ToolCall { Id = "b", Name = "boom", Error = false });
        interaction.End();

        Assert.Empty(recorder.Named("skipped"));
        Assert.Empty(recorder.Named("boomed"));
        Assert.Equal(2, (long)recorder.Response()["tool_call_count"]!);
        Assert.Contains(errors, e => e.Info.Kind == ErrorKind.UserCallback);
    }

    [Fact]
    public void ToolEvents_PropertiesThrows_EventWithoutCustomProps()
    {
        var recorder = Rules(new() { ["lookup"] = new("looked_up") { Properties = (_, _) => throw new InvalidOperationException("properties failed") } });
        var interaction = Start();

        interaction.RecordToolCall(new ToolCall { Id = "t1", Name = "lookup", Error = false });
        interaction.End();

        var e = Assert.Single(recorder.Named("looked_up"));
        Assert.Equal("success", (string?)e["tool_status"]);
        Assert.Contains(errors, x => x.Info.Kind == ErrorKind.UserCallback);
    }

    [Fact]
    public void ToolEvents_PropertiesOverBudget_SentWithoutThem()
    {
        var recorder = Rules(new()
        {
            ["lookup"] = new("looked_up") { Properties = (_, _) => new Dictionary<string, object?> { ["big"] = new string('x', 40_000), ["small"] = 1 } },
        });
        var interaction = Start();

        interaction.RecordToolCall(new ToolCall { Id = "t1", Name = "lookup", Error = false });
        interaction.End();

        var e = Assert.Single(recorder.Named("looked_up"));
        Assert.False(e.ContainsKey("big"));
        Assert.False(e.ContainsKey("small"));
        Assert.Equal("lookup", (string?)e["tool_name"]);
        Assert.Contains(warnings, w => w.Contains("looked_up was over 30000 bytes", StringComparison.Ordinal));
    }

    [Fact]
    public void ToolEvents_SameIdTwoReports_OneEventWithDuration()
    {
        var recorder = Rules(new() { ["lookup"] = "looked_up" });
        var interaction = Start();

        interaction.RecordToolCall(new ToolCall { Id = "t1", Name = "lookup" });
        interaction.RecordToolCall(new ToolCall { Id = "t1", Name = "lookup", Error = false, DurationMs = 40 });
        interaction.End();

        var e = Assert.Single(recorder.Named("looked_up"));
        Assert.Equal(40, (long)e["tool_duration_ms"]!);
        Assert.Equal(1, (long)recorder.Response()["tool_call_count"]!);
    }

    [Fact]
    public void ToolResult_HugeSharedGraph_OutcomeAndRuleInputsReadFullValue()
    {
        var row = Enumerable.Range(0, 1000).Select(n => (object?)n).ToList();
        var graph = Enumerable.Repeat<object?>(row, 2000).ToList();
        object? seen = null;
        var recorder = Rules(new()
        {
            ["fetch"] = new("fetched")
            {
                When = (_, result) =>
                {
                    seen = result;
                    return true;
                },
            },
        });
        var interaction = Start();

        interaction.RecordToolCall(new ToolCall { Id = "t1", Name = "fetch" });
        interaction.RecordToolResult(new ToolResult { Id = "t1", Error = false, Result = graph });
        interaction.End();

        Assert.Same(graph, seen);
        var e = Assert.Single(recorder.Named("fetched"));
        Assert.Equal("success", (string?)e["tool_status"]);
        Assert.Equal(JsonSerializer.SerializeToUtf8Bytes(graph).LongLength, (long)e["result_size_bytes"]!);
    }

    [Fact]
    public void ValueCapture_BudgetedCopy_DoesNotChangeStatus()
    {
        var big = Enumerable.Range(0, 50_000).Select(n => (object?)$"m{n}").ToList();
        var recorder = Captured.Configure(o =>
        {
            o.EmitLlmCalls = true;
            o.CaptureContent = CaptureContentPolicy.All;
            o.EventRules = new Dictionary<string, ToolEventRule> { ["fetch"] = "fetched" };
        });
        var interaction = Start();

        interaction.RecordCall(new LlmCall { Provider = "openai", Model = "m", OutputToolCalls = big, OutputText = "done" });
        interaction.RecordToolCall(new ToolCall { Id = "t1", Name = "fetch", Error = false, Result = big });
        interaction.End();

        Assert.Equal("success", (string?)recorder.Response()["response_status"]);
        var call = Assert.Single(recorder.Named("ai_llm_response_received"));
        Assert.True(call["output_tool_calls"] is null || call["output_tool_calls"]!.AsArray().Count < big.Count);
        var e = Assert.Single(recorder.Named("fetched"));
        Assert.Equal("success", (string?)e["tool_status"]);
        Assert.Equal(JsonSerializer.SerializeToUtf8Bytes(big).LongLength, (long)e["result_size_bytes"]!);
    }

    [Fact]
    public void ValueSize_NestedPastMaxDepth_UnknownNotStackOverflow()
    {
        object? deep = "x";
        for (var n = 0; n < 100_000; n++) deep = new List<object?> { deep };
        object? shallow = "x";
        for (var n = 0; n < 32; n++) shallow = new List<object?> { shallow };
        long? deepSize = -1, shallowSize = -1;

        // A thread with the default stack: without the depth cap this overflows it and kills the process.
        var thread = new Thread(() =>
        {
            deepSize = ValueSize.Of(deep);
            shallowSize = ValueSize.Of(shallow);
        });
        thread.Start();

        Assert.True(thread.Join(TimeSpan.FromSeconds(30)));
        Assert.Null(deepSize);
        Assert.Equal(JsonSerializer.SerializeToUtf8Bytes(shallow).LongLength, shallowSize);
    }

    // From another thread: Monitor is reentrant, so only another thread shows a lock held around app code.
    private static void RecordFromAnotherThread(Interaction interaction) => Task.Run(() =>
    {
        interaction.RecordToolCall(new ToolCall { Id = "t1", Name = "lookup", Error = false });
        interaction.RecordToolResult(new ToolResult { Id = "t1", Error = false });
    }).Wait();

    private Recorder Rules(Dictionary<string, ToolEventRule> rules) => Captured.Configure(o =>
    {
        o.EventRules = rules;
        o.OnError = (e, i) =>
        {
            lock (errors) errors.Add((e, i));
        };
    });

    private static Interaction Start() => RudderStackAI.StartInteraction(new() { UserId = "u" });

    private static Dictionary<string, JsonObject> Breakdown(Recorder recorder) =>
        recorder.Response()["tool_breakdown"]!.AsArray().ToDictionary(g => (string)g!["tool_name"]!, g => g!.AsObject());
}
