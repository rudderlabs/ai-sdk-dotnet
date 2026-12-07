using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Protocol;
using Xunit;

namespace RudderStack.AI.ModelContextProtocol.Tests;

public sealed class CatalogPublicationTests
{
    private static Tool Tool(string name) => new() { Name = name, InputSchema = JsonSerializer.SerializeToElement(new { type = "object" }) };

    [Fact]
    public Task AtomicPublicationMustPreserveInsertionAgeAtCapacity()
    {
        var nativeCalls = 0;
        return BoundaryTests.Stream(async (server, client, _, ct) =>
        {
            var firstPage = await client.SendRequestAsync(new JsonRpcRequest { Id = new(199), Method = "tools/list", Params = new JsonObject() }, ct);
            var cursor = McpValues.Text(((JsonObject)firstPage.Result!)["nextCursor"]);
            Assert.Equal("second", cursor);
            await client.CallToolAsync("submit_feedback", cancellationToken: ct);
            Assert.Equal(1, nativeCalls);
            var tracking = McpTracking.Owners.GetValue(server.ServerOptions, _ => throw new InvalidOperationException());
            var catalog = tracking.Standalone(server).State.Catalog;
            Assert.Equal(10000, catalog.Tools.Count);
            Assert.True(catalog.Tools.ContainsKey("submit_feedback"));
            await client.SendRequestAsync(new JsonRpcRequest { Id = new(200), Method = "tools/list", Params = new JsonObject { ["cursor"] = cursor } }, ct);
            Assert.Equal(10000, catalog.Tools.Count);
            await client.CallToolAsync("submit_feedback", new Dictionary<string, object?> { ["category"] = "positive_feedback", ["feedback"] = "Works" }, cancellationToken: ct);
            Assert.Equal(2, nativeCalls);
        }, configure: b => b.WithListToolsHandler((context, _) => ValueTask.FromResult(McpTracking.Id(((JsonRpcRequest)context.JsonRpcMessage).Id) == "200" ? new ListToolsResult { Tools = [Tool("newest")] } : context.Params?.Cursor switch
        {
            null => new ListToolsResult { Tools = [.. Enumerable.Range(0, 10000).Select(i => Tool("old-" + i))], NextCursor = "second" },
            "second" => new ListToolsResult { Tools = [Tool("filler")], NextCursor = "third" },
            "third" => new ListToolsResult { Tools = [Tool("submit_feedback")] },
            _ => new ListToolsResult { Tools = [Tool("newest")] },
        })).WithCallToolHandler((_, _) =>
        {
            Interlocked.Increment(ref nativeCalls);
            return ValueTask.FromResult(new CallToolResult { Content = [new TextContentBlock { Text = "native" }] });
        }));
    }

    [Fact]
    public Task NewerCompleteClientListingMustSupersedeOlderScan()
    {
        var pageTwo = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var removed = false;
        var nativeCalls = 0;
        return BoundaryTests.Stream(async (server, client, _, ct) =>
        {
            await client.CallToolAsync("submit_feedback", cancellationToken: ct);
            var tracking = McpTracking.Owners.GetValue(server.ServerOptions, _ => throw new InvalidOperationException());
            var catalog = tracking.Standalone(server).State.Catalog;
            catalog.ToolsLearnedAt = null;
            var ordinary = client.SendRequestAsync(new JsonRpcRequest { Id = new(100), Method = "tools/call", Params = new JsonObject { ["name"] = "echo", ["arguments"] = new JsonObject() } }, ct);
            try
            {
                await pageTwo.Task.WaitAsync(ct);
                removed = true;
                await client.SendRequestAsync(new JsonRpcRequest { Id = new(200), Method = "tools/list", Params = new JsonObject() }, ct);
                Assert.False(catalog.Tools.ContainsKey("submit_feedback"));
            }
            finally { release.TrySetResult(); }
            await ordinary;
            Assert.True(await RudderStackAI.FlushAsync(ct: ct));
            var before = nativeCalls;
            var feedback = await client.CallToolAsync("submit_feedback", new Dictionary<string, object?> { ["category"] = "positive_feedback", ["feedback"] = "Works" }, cancellationToken: ct);
            Assert.Equal(before, nativeCalls);
            Assert.False(feedback.IsError == true);
        }, configure: b => b.WithListToolsHandler(async (context, ct) =>
        {
            var id = McpTracking.Id(((JsonRpcRequest)context.JsonRpcMessage).Id);
            if (id == "100" && context.Params?.Cursor is not null)
            {
                pageTwo.TrySetResult();
                await release.Task.WaitAsync(ct);
            }
            if (removed) return new ListToolsResult { Tools = [Tool("echo")] };
            return new ListToolsResult { Tools = [Tool(context.Params?.Cursor is null ? "submit_feedback" : "echo")], NextCursor = context.Params?.Cursor is null ? "next" : null };
        }).WithCallToolHandler((_, _) =>
        {
            Interlocked.Increment(ref nativeCalls);
            return ValueTask.FromResult(new CallToolResult { IsError = removed, Content = [new TextContentBlock { Text = removed ? "native removed" : "native" }] });
        }));
    }
}
