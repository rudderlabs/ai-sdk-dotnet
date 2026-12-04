extern alias Rudder;

using System.Diagnostics;
using System.Reflection;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using Xunit;

namespace RudderStack.AI.ModelContextProtocol.Tests;

public sealed class PipelineRegressionTests
{
    [Fact]
    public Task IdentityFlowsThroughProductionRequest() => BoundaryTests.Stream(async (_, client, recorder, ct) =>
    {
        await client.CallToolAsync("echo", cancellationToken: ct);
        Assert.True(await RudderStackAI.FlushAsync(ct: ct));
        var p = Assert.Single(recorder.Tracks, t => McpValues.Text(t["event"]) == "mcp_tool_called")["properties"]!;
        Assert.Equal("account", McpValues.Text(p["account_id"]));
    });

    [Fact]
    public Task PendingIdentityDoesNotBlockResponseAndUsesSnapshot() => BoundaryTests.Stream(async (server, client, recorder, ct) =>
    {
        var tracker = McpTracking.Owners.GetValue(server.ServerOptions, _ => throw new InvalidOperationException());
        var identity = new TaskCompletionSource<McpIdentity?>(TaskCreationOptions.RunContinuationsAsynchronously);
        McpIdentifyContext? snapshot = null;
        tracker.Options.IdentifyAsync = (context, _) => { snapshot = context; return new(identity.Task); };
        var call = client.CallToolAsync("echo", new Dictionary<string, object?> { ["text"] = "original" }, cancellationToken: ct).AsTask();
        try
        {
            var first = await Task.WhenAny(call, Task.Delay(500, ct));
            Assert.Same(call, first);
            Assert.Equal("original", McpValues.Text(snapshot?.Arguments?["text"]));
            Assert.Empty(tracker.Standalone(server).State.Pending);
            Assert.DoesNotContain(recorder.Tracks, t => McpValues.Text(t["event"]) == "mcp_tool_called");
        }
        finally { identity.TrySetResult(new() { UserId = "deferred", AccountId = "deferred-account" }); }
        await call;
        Assert.True(await RudderStackAI.FlushAsync(ct: ct));
        var track = Assert.Single(recorder.Tracks, t => McpValues.Text(t["event"]) == "mcp_tool_called");
        Assert.Equal("deferred", McpValues.Text(track["userId"]));
        Assert.Equal("deferred-account", McpValues.Text(track["properties"]?["account_id"]));
    });

    [Fact]
    public Task PendingIdentityAppliesToNestedElicitation() => BoundaryTests.Stream(async (server, client, recorder, ct) =>
    {
        var tracker = McpTracking.Owners.GetValue(server.ServerOptions, _ => throw new InvalidOperationException());
        var identity = new TaskCompletionSource<McpIdentity?>(TaskCreationOptions.RunContinuationsAsynchronously);
        tracker.Options.IdentifyAsync = (_, _) => new(identity.Task);
        var call = client.CallToolAsync("echo", new Dictionary<string, object?> { ["mode"] = "elicit" }, cancellationToken: ct).AsTask();
        try { await call.WaitAsync(TimeSpan.FromSeconds(1), ct); }
        finally { identity.TrySetResult(new() { UserId = "nested", AccountId = "nested-account" }); }
        Assert.True(await RudderStackAI.FlushAsync(ct: ct));
        var track = Assert.Single(recorder.Tracks, t => McpValues.Text(t["event"]) == "mcp_elicitation_completed");
        Assert.Equal("nested", McpValues.Text(track["userId"]));
        Assert.Equal("nested-account", McpValues.Text(track["properties"]?["account_id"]));
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task CallGapUsesCompletionWhenIdentityResolvesLate(bool deferred)
    {
        var requests = new List<McpTracking.Request>();
        return BoundaryTests.Stream(async (server, client, recorder, ct) =>
        {
            var tracker = McpTracking.Owners.GetValue(server.ServerOptions, _ => throw new InvalidOperationException());
            var identity = new TaskCompletionSource<McpIdentity?>(TaskCreationOptions.RunContinuationsAsynchronously);
            if (!deferred) identity.SetResult(new() { UserId = "gap-user" });
            tracker.Options.IdentifyAsync = (_, _) => new(identity.Task);
            Task Call(int id) => client.SendRequestAsync(new JsonRpcRequest { Id = new(id), Method = "tools/call", Params = new JsonObject { ["name"] = "echo", ["arguments"] = new JsonObject(), ["_meta"] = new JsonObject { ["com.rudderstack/interaction_id"] = "ca761232-ed42-11ce-bacd-00aa0057b223" } } }, ct);
            try
            {
                await Call(100);
                Assert.NotNull(requests[0].End);
                if (deferred) Assert.Null(requests[0].Counter);
            }
            finally { identity.TrySetResult(new() { UserId = "gap-user" }); }
            Assert.True(await RudderStackAI.FlushAsync(ct: ct));
            await Call(101);
            Assert.True(await RudderStackAI.FlushAsync(ct: ct));
            var p = Assert.Single(recorder.Tracks, t => McpValues.Text(t["event"]) == "mcp_tool_called" && t["properties"]?["call_index"]?.GetValue<int>() == 1)["properties"]!;
            Assert.Equal(Stopwatch.GetElapsedTime(requests[0].End!.Value, requests[1].Start).TotalMilliseconds, p["ms_since_previous_call"]!.GetValue<double>());
        }, configure: b => b.WithRequestFilters(f => f.AddCallToolFilter(next => async (context, ct) =>
        {
            requests.Add(McpTracking.Current!);
            await Task.Delay(100, ct);
            return await next(context, ct);
        })));
    }

    [Fact]
    public Task FinalOutgoingFilterResultIsCaptured() => BoundaryTests.Stream(async (_, client, recorder, ct) =>
    {
        var result = await client.CallToolAsync("echo", new Dictionary<string, object?> { ["mode"] = "error" }, cancellationToken: ct);
        Assert.Equal("Public failure", Assert.IsType<TextContentBlock>(Assert.Single(result.Content)).Text);
        Assert.True(await RudderStackAI.FlushAsync(ct: ct));
        var p = Assert.Single(recorder.Tracks, t => McpValues.Text(t["event"]) == "mcp_tool_called")["properties"]!;
        Assert.Equal("Public failure", McpValues.Text(p["error_message"]));
    }, configure: b => b.Services.Configure<McpServerOptions>(o => o.Filters.Message.OutgoingFilters.Add(next => (context, ct) =>
    {
        if (context.JsonRpcMessage is JsonRpcResponse response && response.Result is JsonObject result && result["isError"]?.GetValue<bool>() == true)
            result["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = "Public failure" });
        return next(context, ct);
    })));

    [Fact]
    public Task UnknownToolCallsDoNotRelearnCatalogPerCall()
    {
        var lists = 0;
        return BoundaryTests.Stream(async (_, client, _, ct) =>
        {
            await client.ListToolsAsync(cancellationToken: ct);
            var before = lists;
            for (var i = 0; i < 3; i++) await client.CallToolAsync("unregistered-" + i, cancellationToken: ct);
            Assert.Equal(before, lists);
        }, configure: b => b.WithListToolsHandler((_, _) =>
        {
            Interlocked.Increment(ref lists);
            return ValueTask.FromResult(new ListToolsResult { Tools = [] });
        }));
    }

    [Fact]
    public Task StandaloneElicitationCancellationEmitsOnce()
    {
        var received = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        RequestId elicitationId = default;
        return BoundaryTests.Stream(async (server, _, recorder, ct) =>
        {
            using var cancel = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var pending = server.ElicitWithRudderStackAsync(new() { Message = "Confirm?", RequestedSchema = new() }, cancel.Token).AsTask();
            await received.Task.WaitAsync(ct);
            await server.SendMessageAsync(new JsonRpcNotification { Method = "notifications/cancelled", Params = new JsonObject { ["requestId"] = JsonNode.Parse(McpTracking.Id(elicitationId)) } }, ct);
            await cancel.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await pending);
            Assert.True(await RudderStackAI.FlushAsync(ct: ct));
            Assert.Single(recorder.Tracks, t => McpValues.Text(t["event"]) == "mcp_elicitation_completed");
        }, configure: b => b.Services.Configure<McpServerOptions>(o => o.Filters.Message.OutgoingFilters.Add(next => async (context, ct) =>
        {
            await next(context, ct);
            if (context.JsonRpcMessage is JsonRpcRequest { Method: "elicitation/create" } request) { elicitationId = request.Id; received.TrySetResult(); }
        })), clientConfigure: o => o.Handlers.ElicitationHandler = async (_, ct) =>
        {
            await Task.Delay(Timeout.Infinite, ct);
            return new ElicitResult { Action = "cancel" };
        });
    }

    [Fact]
    public Task CancelledUntrackedRequestIsRemoved() => BoundaryTests.Stream(async (server, _, _, ct) =>
    {
        var tracking = McpTracking.Owners.GetValue(server.ServerOptions, _ => throw new InvalidOperationException());
        var request = await tracking.BeforeIncoming(new(server, new JsonRpcRequest { Id = new(900), Method = "tools/list", Params = new JsonObject() }), ct);
        Assert.NotNull(request);
        McpTracking.Cancelled(request);
        Assert.Empty(request.State.Pending);
    });

    [Fact]
    public Task LateCancellationCannotChangeClaimedSuccess() => BoundaryTests.Stream((server, _, _, _) =>
    {
        var tracking = McpTracking.Owners.GetValue(server.ServerOptions, _ => throw new InvalidOperationException());
        var request = tracking.Standalone(server);
        request.Message.Method = "tools/call";
        request.Finished = 1;
        McpTracking.Cancelled(request);
        Assert.Null(request.Cancelled);
        Assert.Null(request.End);
        return Task.CompletedTask;
    });

    [Fact]
    public void OverflowEvictsByInsertionAgeAfterSlotReuse()
    {
        McpTracking.ResetForTests();
        var map = (IDictionary<string, McpTracking.Counter>)typeof(McpTracking).GetField("counters", BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null)!;
        var bound = typeof(McpTracking).GetMethod("Bound", BindingFlags.NonPublic | BindingFlags.Static)!.MakeGenericMethod(typeof(McpTracking.Counter));
        for (var i = 0; i < 10003; i++) { map[i.ToString(System.Globalization.CultureInfo.InvariantCulture)] = new(); bound.Invoke(null, [map]); }
        Assert.Equal(10000, map.Count);
        Assert.False(map.ContainsKey("2"));
        Assert.True(map.ContainsKey("10001"));
        Assert.True(map.ContainsKey("10002"));
    }

    [Fact]
    public void ResourceTemplateMatchingIsLinearTime()
    {
        var uri = new string('a', 100000) + "!";
        var watch = Stopwatch.StartNew();
        Assert.False(McpValues.Match(uri, @"\A(a+)+\z"));
        Assert.True(watch.Elapsed < TimeSpan.FromMilliseconds(500));
    }
}
