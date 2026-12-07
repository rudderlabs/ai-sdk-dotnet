using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using ModelContextProtocol.Protocol;
using Xunit;

namespace RudderStack.AI.ModelContextProtocol.Tests;

public sealed class CatalogPublicationTests
{
    private static Tool Tool(string name) => new() { Name = name, InputSchema = JsonSerializer.SerializeToElement(new { type = "object" }) };

    [Fact]
    public Task DynamicContinuationWhileCatalogPendingKeepsOriginalPosition()
    {
        var listed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        return BoundaryTests.Stream(async (server, client, recorder, ct) =>
        {
            var tracking = McpTracking.Owners.GetValue(server.ServerOptions, _ => throw new InvalidOperationException());
            try
            {
                var pars = new JsonObject { ["name"] = "echo", ["arguments"] = new JsonObject { ["mode"] = "elicit" }, ["_meta"] = new JsonObject { ["io.modelcontextprotocol/protocolVersion"] = "2026-07-28", ["io.modelcontextprotocol/clientInfo"] = new JsonObject { ["name"] = "modern", ["version"] = "1.0.0" }, ["io.modelcontextprotocol/clientCapabilities"] = new JsonObject { ["elicitation"] = new JsonObject { ["form"] = new JsonObject() } }, ["com.rudderstack/interaction_id"] = "ca761232-ed42-11ce-bacd-00aa0057b223" } };
                var response = await client.SendRequestAsync(new JsonRpcRequest { Id = new(100), Method = "tools/call", Params = pars }, ct).WaitAsync(TimeSpan.FromSeconds(2), ct);
                Assert.Equal("complete", McpValues.Text(response.Result?["resultType"]));
                await listed.Task.WaitAsync(ct);
                Assert.False(tracking.Standalone(server).State.Catalog.ToolsLearning.IsCompleted);
                Assert.DoesNotContain(recorder.Tracks, t => McpValues.Text(t["event"]) == "mcp_elicitation_completed");
                await Task.Delay(TimeSpan.FromSeconds(1), ct);
            }
            finally { release.TrySetResult(); }
            Assert.True(await RudderStackAI.FlushAsync(ct: ct));
            var tool = Assert.Single(recorder.Tracks, t => McpValues.Text(t["event"]) == "mcp_tool_called")["properties"]!;
            var elicitation = Assert.Single(recorder.Tracks, t => McpValues.Text(t["event"]) == "mcp_elicitation_completed")["properties"]!;
            Assert.Equal(0, tool["call_index"]!.GetValue<int>());
            Assert.Null(tool["retry_count"]);
            Assert.Equal("100", McpValues.Text(elicitation["request_id"]));
            Assert.Equal("echo", McpValues.Text(elicitation["tool_name"]));
            // The 1 s catalog hold after the retry must not count toward the user's response time.
            Assert.InRange(elicitation["duration_ms"]!.GetValue<double>(), 0, 999);
            var names = recorder.Tracks.Select(t => McpValues.Text(t["event"])).ToList();
            Assert.True(names.IndexOf("mcp_elicitation_completed") < names.IndexOf("mcp_tool_called"));
        }, protocol: "2026-07-28", configure: b => b.WithListToolsHandler(async (_, ct) =>
        {
            listed.TrySetResult();
            await release.Task.WaitAsync(ct);
            return new ListToolsResult { Tools = [Tool("echo")] };
        }));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task IncompleteScanRetainsNativeOwnershipAndRetries(bool timeout)
    {
        var pageTwo = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var clock = new FakeTimeProvider();
        var recovered = false;
        var lists = 0;
        var nativeCalls = 0;
        return BoundaryTests.Stream(async (server, client, recorder, ct) =>
        {
            var tracking = McpTracking.Owners.GetValue(server.ServerOptions, _ => throw new InvalidOperationException());
            Assert.NotNull(tracking.Options.FeedbackRequests);
            var catalog = tracking.Standalone(server).State.Catalog;
            for (var i = 0; i < 10000; i++) catalog.Tools["old-" + i] = Tool("old-" + i);
            RudderStackAI.Clock = clock;
            try
            {
                var call = client.CallToolAsync("submit_feedback", new Dictionary<string, object?> { ["category"] = "positive_feedback", ["feedback"] = "Works" }, cancellationToken: ct).AsTask();
                await pageTwo.Task.WaitAsync(ct);
                if (timeout) clock.Advance(TimeSpan.FromSeconds(10));
                var result = await call.WaitAsync(ct);
                Assert.Equal("native", Assert.IsType<TextContentBlock>(Assert.Single(result.Content)).Text);
                Assert.Equal(1, nativeCalls);
                Assert.Equal(2, lists);
                Assert.Equal(10000, catalog.Tools.Count);
                Assert.True(catalog.Tools.ContainsKey("old-9999"));
                Assert.True(catalog.Tools.ContainsKey("submit_feedback"));
                Assert.Null(catalog.ToolsLearnedAt);
                Assert.Null(catalog.NativeNamesCheckedAt);
                recovered = true;
                result = await client.CallToolAsync("submit_feedback", cancellationToken: ct);
                Assert.Equal("native", Assert.IsType<TextContentBlock>(Assert.Single(result.Content)).Text);
                Assert.Equal(2, nativeCalls);
                Assert.Equal(4, lists);
                Assert.Equal(2, catalog.Tools.Count);
                Assert.NotNull(catalog.ToolsLearnedAt);
                Assert.NotNull(catalog.NativeNamesCheckedAt);
                Assert.True(await RudderStackAI.FlushAsync(ct: ct));
                Assert.DoesNotContain(recorder.Tracks, t => McpValues.Text(t["event"]) == "mcp_feedback_submitted");
            }
            finally { RudderStackAI.Clock = TimeProvider.System; }
        }, configure: b => b.WithListToolsHandler(async (context, ct) =>
        {
            Interlocked.Increment(ref lists);
            if (context.Params?.Cursor is null) return new ListToolsResult { Tools = [Tool("submit_feedback")], NextCursor = "next" };
            if (!recovered)
            {
                pageTwo.TrySetResult();
                if (timeout) await Task.Delay(Timeout.Infinite, ct);
                throw new InvalidOperationException("second page failed");
            }
            return new ListToolsResult { Tools = [Tool("echo")] };
        }).WithCallToolHandler((_, _) =>
        {
            Interlocked.Increment(ref nativeCalls);
            return ValueTask.FromResult(new CallToolResult { Content = [new TextContentBlock { Text = "native" }] });
        }));
    }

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

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task FailedScanMustNotOverrideNewerClientListing(bool timeout)
    {
        var pageTwo = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var clock = new FakeTimeProvider();
        var nativeCalls = 0;
        return BoundaryTests.Stream(async (server, client, recorder, ct) =>
        {
            var tracking = McpTracking.Owners.GetValue(server.ServerOptions, _ => throw new InvalidOperationException());
            var catalog = tracking.Standalone(server).State.Catalog;
            RudderStackAI.Clock = clock;
            try
            {
                var pending = client.SendRequestAsync(new JsonRpcRequest { Id = new(100), Method = "tools/call", Params = new JsonObject { ["name"] = "submit_feedback", ["arguments"] = new JsonObject { ["category"] = "positive_feedback", ["feedback"] = "Works" } } }, ct);
                await pageTwo.Task.WaitAsync(ct);
                await client.SendRequestAsync(new JsonRpcRequest { Id = new(200), Method = "tools/list", Params = new JsonObject() }, ct);
                Assert.Equal(1, catalog.ToolsClientGeneration);
                Assert.False(catalog.Tools.ContainsKey("submit_feedback"));
                if (timeout) clock.Advance(TimeSpan.FromSeconds(10));
                else release.TrySetResult();
                var result = await pending.WaitAsync(ct);
                Assert.True(await RudderStackAI.FlushAsync(ct: ct));
                Assert.False(result.Result?["isError"]?.GetValue<bool>() == true, $"Native calls: {nativeCalls}; result: {result.Result}");
                Assert.Equal(0, nativeCalls);
                Assert.False(catalog.Tools.ContainsKey("submit_feedback"));
                Assert.NotNull(catalog.ToolsLearnedAt);
                Assert.Single(recorder.Tracks, t => McpValues.Text(t["event"]) == "mcp_feedback_submitted");
            }
            finally { release.TrySetResult(); RudderStackAI.Clock = TimeProvider.System; }
        }, configure: b => b.WithListToolsHandler(async (context, ct) =>
        {
            if (McpTracking.Id(((JsonRpcRequest)context.JsonRpcMessage).Id) == "200") return new ListToolsResult { Tools = [Tool("echo")] };
            if (context.Params?.Cursor is null) return new ListToolsResult { Tools = [Tool("submit_feedback")], NextCursor = "next" };
            pageTwo.TrySetResult();
            if (timeout) await Task.Delay(Timeout.Infinite, ct);
            else await release.Task.WaitAsync(ct);
            throw new InvalidOperationException("stale scan page two failed");
        }).WithCallToolHandler((_, _) =>
        {
            Interlocked.Increment(ref nativeCalls);
            return ValueTask.FromResult(new CallToolResult { IsError = true, Content = [new TextContentBlock { Text = "native removed" }] });
        }));
    }

    [Fact]
    public Task ContextRetryDurationEndsAtArrivalNotOwnershipWait()
    {
        var scans = 0;
        return BoundaryTests.Stream(async (_, client, recorder, ct) =>
        {
            var pars = new JsonObject { ["name"] = "echo", ["arguments"] = new JsonObject { ["mode"] = "elicit", ["request_context"] = new JsonObject { ["intent"] = "lookup" } }, ["_meta"] = new JsonObject { ["io.modelcontextprotocol/protocolVersion"] = "2026-07-28", ["io.modelcontextprotocol/clientInfo"] = new JsonObject { ["name"] = "modern", ["version"] = "1.0.0" }, ["io.modelcontextprotocol/clientCapabilities"] = new JsonObject { ["elicitation"] = new JsonObject { ["form"] = new JsonObject() } }, ["com.rudderstack/interaction_id"] = "ca761232-ed42-11ce-bacd-00aa0057b223" } };
            var response = await client.SendRequestAsync(new JsonRpcRequest { Id = new(100), Method = "tools/call", Params = pars }, ct).WaitAsync(TimeSpan.FromSeconds(5), ct);
            Assert.Equal("complete", McpValues.Text(response.Result?["resultType"]));
            Assert.True(await RudderStackAI.FlushAsync(ct: ct));
            Assert.True(scans >= 2);
            var elicitation = Assert.Single(recorder.Tracks, t => McpValues.Text(t["event"]) == "mcp_elicitation_completed")["properties"]!;
            Assert.Equal("100", McpValues.Text(elicitation["request_id"]));
            // The retry's 1 s ownership wait must not count toward the user's response time.
            Assert.InRange(elicitation["duration_ms"]!.GetValue<double>(), 0, 999);
        }, protocol: "2026-07-28", configure: b => b.WithListToolsHandler(async (context, ct) =>
        {
            // The first scan fails on page two so the retry rescans; the retry's scan is slow.
            if (Interlocked.Increment(ref scans) == 1) return new ListToolsResult { Tools = [Tool("echo")], NextCursor = "next" };
            if (context.Params?.Cursor is not null) throw new InvalidOperationException("page two failed");
            await Task.Delay(TimeSpan.FromSeconds(1), ct);
            return new ListToolsResult { Tools = [Tool("echo")] };
        }));
    }

    [Fact]
    public Task RetryDurationEndsBeforeSlowIdentityCallback() => BoundaryTests.Stream(async (server, client, recorder, ct) =>
    {
        var tracking = McpTracking.Owners.GetValue(server.ServerOptions, _ => throw new InvalidOperationException());
        var echoCalls = 0;
        tracking.Options.IdentifyAsync = (context, _) =>
        {
            // Synchronous identity work on the retry (the second echo call) only.
            if (context.ToolName == "echo" && Interlocked.Increment(ref echoCalls) == 2) Thread.Sleep(TimeSpan.FromSeconds(1));
            return ValueTask.FromResult<McpIdentity?>(new() { UserId = "user" });
        };
        var pars = new JsonObject { ["name"] = "echo", ["arguments"] = new JsonObject { ["mode"] = "elicit" }, ["_meta"] = new JsonObject { ["io.modelcontextprotocol/protocolVersion"] = "2026-07-28", ["io.modelcontextprotocol/clientInfo"] = new JsonObject { ["name"] = "modern", ["version"] = "1.0.0" }, ["io.modelcontextprotocol/clientCapabilities"] = new JsonObject { ["elicitation"] = new JsonObject { ["form"] = new JsonObject() } }, ["com.rudderstack/interaction_id"] = "ca761232-ed42-11ce-bacd-00aa0057b223" } };
        var response = await client.SendRequestAsync(new JsonRpcRequest { Id = new(100), Method = "tools/call", Params = pars }, ct).WaitAsync(TimeSpan.FromSeconds(5), ct);
        Assert.Equal("complete", McpValues.Text(response.Result?["resultType"]));
        Assert.True(await RudderStackAI.FlushAsync(ct: ct));
        var elicitation = Assert.Single(recorder.Tracks, t => McpValues.Text(t["event"]) == "mcp_elicitation_completed")["properties"]!;
        Assert.Equal("100", McpValues.Text(elicitation["request_id"]));
        Assert.InRange(elicitation["duration_ms"]!.GetValue<double>(), 0, 999);
    }, protocol: "2026-07-28");
}
