extern alias Rudder;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Protocol;
using Xunit;
namespace RudderStack.AI.ModelContextProtocol.Tests;

public sealed class CompletionRegressionTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task CapabilitiesIgnoreNullAndOmitEmpty(bool roots) => BoundaryTests.Stream(async (server, _, recorder, ct) =>
    {
        var tracking = McpTracking.Owners.GetValue(server.ServerOptions, _ => throw new InvalidOperationException());
        var caps = new JsonObject { ["private-key"] = null };
        if (roots) caps["roots"] = new JsonObject();
        var request = new JsonRpcRequest { Id = new(990), Method = "initialize", Params = new JsonObject { ["clientInfo"] = new JsonObject { ["name"] = "capability-probe", ["version"] = "1.0.0" }, ["capabilities"] = caps } };
        await tracking.BeforeIncoming(new(server, request), ct);
        var completion = tracking.BeforeOutgoing(new(server, new JsonRpcResponse { Id = request.Id, Result = new JsonObject { ["protocolVersion"] = "2025-11-25" } }));
        McpTracking.OutgoingFinished(completion, true);
        Assert.True(await RudderStackAI.FlushAsync(ct: ct));
        var p = Assert.Single(recorder.Tracks, t => McpValues.Text(t["properties"]?["client_name"]) == "capability-probe")["properties"]!;
        if (roots) Assert.Equal("[\"roots\"]", p["client_capabilities"]!.ToJsonString());
        else Assert.Null(p["client_capabilities"]);
    });
    [Fact]
    public Task EmptyCapabilitiesShouldBeOmitted() => BoundaryTests.Stream(async (_, _, recorder, ct) =>
    {
        await RudderStackAI.FlushAsync(ct: ct);
        var p = recorder.Tracks.Single(t => McpValues.Text(t["event"]) == "mcp_client_seen")["properties"]!.AsObject();
        Assert.Null(p["client_capabilities"]);
    }, elicit: false);
    [Fact]
    public Task InvalidArgumentsKeepExactRegisteredNamesAndRawSort() => BoundaryTests.Stream(async (_, client, recorder, ct) =>
    {
        var longName = new string('a', 80);
        await client.CallToolAsync("echo", new Dictionary<string, object?> { [longName] = 1, ["zknown"] = 2, ["zzunknown"] = 3 }, cancellationToken: ct);
        await RudderStackAI.FlushAsync(ct: ct);
        var p = recorder.Tracks.Single(t => McpValues.Text(t["event"]) == "mcp_tool_called")["properties"]!.AsObject();
        var actual = p["invalid_arguments"]!.AsArray().Select(McpValues.Text).ToArray();
        Assert.Equal(new[] { longName, "zknown", "unknown" }, actual);
    }, configure: b => b.WithListToolsHandler((_, _) => ValueTask.FromResult(new ListToolsResult { Tools = [new Tool { Name = "echo", InputSchema = System.Text.Json.JsonSerializer.SerializeToElement(new JsonObject { ["type"] = "object", ["properties"] = new JsonObject { [new string('a', 80)] = new JsonObject { ["type"] = "string" }, ["zknown"] = new JsonObject { ["type"] = "string" } }, ["additionalProperties"] = false }) }] })).WithCallToolHandler((_, _) => ValueTask.FromResult(new CallToolResult { IsError = true, Content = [] })));
    [Fact]
    public Task CancellationRetainsSafeDeclaredProperties()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        return BoundaryTests.Stream(async (server, client, recorder, ct) =>
        {
            var tracking = McpTracking.Owners.GetValue(server.ServerOptions, _ => throw new InvalidOperationException());
            tracking.Options.EventRules = new Dictionary<string, ToolEventRule> { ["echo"] = new("operation_observed") { Properties = (_, _) => new Dictionary<string, object?> { ["safe_marker"] = "retained" } } };
            using var cancel = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var pending = client.SendRequestAsync(new JsonRpcRequest { Id = new RequestId(801), Method = "tools/call", Params = new JsonObject { ["name"] = "echo", ["arguments"] = new JsonObject { ["mode"] = "wait" } } }, cancel.Token);
            await started.Task.WaitAsync(ct);
            await client.SendMessageAsync(new JsonRpcNotification { Method = "notifications/cancelled", Params = new JsonObject { ["requestId"] = 801 } }, ct);
            await cancel.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await pending);
            for (var i = 0; i < 100 && !recorder.Tracks.Any(t => McpValues.Text(t["event"]) == "operation_observed"); i++) await Task.Delay(10, ct);
            Assert.True(await RudderStackAI.FlushAsync(ct: ct));
            var p = Assert.Single(recorder.Tracks, t => McpValues.Text(t["event"]) == "operation_observed")["properties"]!;
            Assert.Equal("error", McpValues.Text(p["tool_status"]));
            Assert.Equal("retained", McpValues.Text(p["safe_marker"]));
        }, configure: b => b.WithRequestFilters(f => f.AddCallToolFilter(next => (context, ct) => { started.TrySetResult(); return next(context, ct); })));
    }
}
