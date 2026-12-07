extern alias Rudder;

using System.Diagnostics;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using Xunit;

namespace RudderStack.AI.ModelContextProtocol.Tests;

public sealed class PipelineRegressionTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task PendingCatalogDoesNotReorderDynamicAndRegisteredCalls(bool inputResponses)
    {
        var listed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        return BoundaryTests.Stream(async (server, client, recorder, ct) =>
        {
            var tracking = McpTracking.Owners.GetValue(server.ServerOptions, _ => throw new InvalidOperationException());
            Task Call(int id, string name)
            {
                var pars = new JsonObject { ["name"] = name, ["arguments"] = new JsonObject(), ["_meta"] = new JsonObject { ["com.rudderstack/interaction_id"] = "ca761232-ed42-11ce-bacd-00aa0057b223" } };
                if (inputResponses && id == 100) pars["inputResponses"] = new JsonObject { ["confirm"] = new JsonObject { ["action"] = "accept" } };
                return client.SendRequestAsync(new JsonRpcRequest { Id = new(id), Method = "tools/call", Params = pars }, ct);
            }
            try
            {
                await Call(100, "dynamic").WaitAsync(TimeSpan.FromSeconds(1), ct);
                await listed.Task.WaitAsync(ct);
                Assert.False(tracking.Standalone(server).State.Catalog.ToolsLearning.IsCompleted);
                await Call(101, "registered").WaitAsync(TimeSpan.FromSeconds(1), ct);
                Assert.DoesNotContain(recorder.Tracks, t => McpValues.Text(t["event"]) == "mcp_elicitation_completed");
            }
            finally { release.TrySetResult(); }
            Assert.True(await RudderStackAI.FlushAsync(ct: ct));
            var dynamicCall = Assert.Single(recorder.Tracks, t => McpValues.Text(t["event"]) == "mcp_tool_called" && McpValues.Text(t["properties"]?["tool_name"]) == "dynamic")["properties"]!;
            var registeredCall = Assert.Single(recorder.Tracks, t => McpValues.Text(t["event"]) == "mcp_tool_called" && McpValues.Text(t["properties"]?["tool_name"]) == "registered")["properties"]!;
            Assert.Equal(0, dynamicCall["call_index"]!.GetValue<int>());
            Assert.Equal(1, registeredCall["call_index"]!.GetValue<int>());
            Assert.NotNull(registeredCall["ms_since_previous_call"]);
            if (inputResponses)
            {
                var elicitation = Assert.Single(recorder.Tracks, t => McpValues.Text(t["event"]) == "mcp_elicitation_completed");
                Assert.Equal("dynamic", McpValues.Text(elicitation["properties"]?["tool_name"]));
            }
        }, configure: b => b.WithTools([McpServerTool.Create(() => "registered", new() { Name = "registered" })])
            .WithListToolsHandler(async (_, ct) =>
            {
                listed.TrySetResult();
                await release.Task.WaitAsync(ct);
                return new ListToolsResult { Tools = [new Tool { Name = "dynamic", InputSchema = JsonSerializer.SerializeToElement(new { type = "object" }) }] };
            }));
    }

    [Theory]
    [InlineData("tools/call")]
    [InlineData("prompts/get")]
    public Task ThrowingTimerCallbackCannotEscapeCatalogDeadline(string method)
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var clock = new FakeTimeProvider();
        return BoundaryTests.Stream(async (_, client, _, ct) =>
        {
            RudderStackAI.Clock = clock;
            try
            {
                await client.SendRequestAsync(new JsonRpcRequest { Id = new(100), Method = method, Params = new JsonObject { ["name"] = "summary", ["arguments"] = new JsonObject() } }, ct);
                await started.Task.WaitAsync(ct);
                clock.Advance(TimeSpan.FromSeconds(10));
                RudderStackAI.Clock = TimeProvider.System;
                Assert.True(await RudderStackAI.FlushAsync(timeout: TimeSpan.FromSeconds(1), ct: ct));
            }
            finally { RudderStackAI.Clock = TimeProvider.System; }
        }, configure: b =>
        {
            async Task Wait(CancellationToken ct)
            {
                using var registration = ct.Register(() => throw new InvalidOperationException("bad cancellation callback"));
                started.TrySetResult();
                await Task.Delay(Timeout.Infinite, ct);
            }
            b.WithListToolsHandler(async (_, ct) => { await Wait(ct); return new ListToolsResult { Tools = [] }; });
            b.WithListPromptsHandler(async (_, ct) => { await Wait(ct); return new ListPromptsResult { Prompts = [] }; });
        });
    }

    [Theory]
    [InlineData("tools/call")]
    [InlineData("prompts/get")]
    public Task SynchronousPromptListMustNotOutliveCatalogDeadline(string method)
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new ManualResetEventSlim();
        var clock = new FakeTimeProvider();
        return BoundaryTests.Stream(async (_, client, _, ct) =>
        {
            RudderStackAI.Clock = clock;
            try
            {
                await client.SendRequestAsync(new JsonRpcRequest { Id = new(100), Method = method, Params = new JsonObject { ["name"] = "summary", ["arguments"] = new JsonObject() } }, ct);
                await started.Task.WaitAsync(ct);
                clock.Advance(TimeSpan.FromSeconds(10));
                RudderStackAI.Clock = TimeProvider.System;
                Assert.True(await RudderStackAI.FlushAsync(timeout: TimeSpan.FromSeconds(1), ct: ct));
            }
            finally { release.Set(); RudderStackAI.Clock = TimeProvider.System; }
        }, configure: b =>
        {
            void Wait() { started.TrySetResult(); release.Wait(CancellationToken.None); }
            b.WithListToolsHandler((_, _) => { Wait(); return ValueTask.FromResult(new ListToolsResult { Tools = [] }); });
            b.WithListPromptsHandler((_, _) => { Wait(); return ValueTask.FromResult(new ListPromptsResult { Prompts = [] }); });
        });
    }

    [Fact]
    public Task CancelledOwnershipWaitStopsBeforeCatalogCompletes()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        return BoundaryTests.Stream(async (server, _, _, ct) =>
        {
            var tracking = McpTracking.Owners.GetValue(server.ServerOptions, _ => throw new InvalidOperationException());
            using var cancel = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var pending = tracking.BeforeIncoming(new(server, new JsonRpcRequest { Id = new(100), Method = "tools/call", Params = new JsonObject { ["name"] = "submit_feedback", ["arguments"] = new JsonObject() } }), cancel.Token).AsTask();
            try
            {
                await started.Task.WaitAsync(ct);
                await cancel.CancelAsync();
                Assert.Null(await pending.WaitAsync(TimeSpan.FromSeconds(1), ct));
            }
            finally { release.TrySetResult(); await pending; }
        }, configure: b => b.WithListToolsHandler(async (_, ct) =>
        {
            started.TrySetResult();
            await release.Task.WaitAsync(ct);
            return new ListToolsResult { Tools = [] };
        }));
    }

    [Fact]
    public Task PromptLaterPageIsVerifiedAfterPartialClientListing() => BoundaryTests.Stream(async (_, client, recorder, ct) =>
    {
        await client.SendRequestAsync(new JsonRpcRequest { Id = new(100), Method = "prompts/list", Params = new JsonObject() }, ct);
        await client.GetPromptAsync("later", cancellationToken: ct);
        Assert.True(await RudderStackAI.FlushAsync(ct: ct));
        var p = Assert.Single(recorder.Tracks, t => McpValues.Text(t["event"]) == "mcp_prompt_used")["properties"]!;
        Assert.Equal("later", McpValues.Text(p["prompt_name"]));
    }, configure: b => b.WithListPromptsHandler((context, _) => ValueTask.FromResult(new ListPromptsResult
    {
        Prompts = [new Prompt { Name = context.Params?.Cursor is null ? "summary" : "later" }],
        NextCursor = context.Params?.Cursor is null ? "next" : null,
    })));

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public Task PendingCatalogDoesNotBlockOrdinaryToolDispatchOrResponse(bool injections, bool error)
    {
        var listed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        McpTracking.Request? request = null;
        return BoundaryTests.Stream(async (server, client, recorder, ct) =>
        {
            var tracking = McpTracking.Owners.GetValue(server.ServerOptions, _ => throw new InvalidOperationException());
            if (!injections) { tracking.Options.RequestContext = null; tracking.Options.FeedbackRequests = null; }
            var call = client.CallToolAsync("echo", new Dictionary<string, object?> { ["text"] = error ? 42 : "private", ["mode"] = error ? "error" : "success" }, cancellationToken: ct).AsTask();
            try
            {
                await listed.Task.WaitAsync(ct);
                await call.WaitAsync(TimeSpan.FromSeconds(1), ct);
                Assert.NotNull(request?.End);
                Assert.DoesNotContain(recorder.Tracks, t => McpValues.Text(t["event"]) == "mcp_tool_called");
                await Task.Delay(100, ct);
            }
            finally { release.TrySetResult(); }
            Assert.True(await RudderStackAI.FlushAsync(ct: ct));
            var p = Assert.Single(recorder.Tracks, t => McpValues.Text(t["event"]) == "mcp_tool_called")["properties"]!;
            Assert.Equal("echo", McpValues.Text(p["tool_name"]));
            Assert.Collection(p["argument_keys"]!.AsArray(), k => Assert.Equal("mode", McpValues.Text(k)), k => Assert.Equal("text", McpValues.Text(k)));
            if (error)
            {
                Assert.Equal("invalid_request", McpValues.Text(p["error_type"]));
                Assert.Equal("text", McpValues.Text(Assert.Single(p["invalid_arguments"]!.AsArray())));
            }
            Assert.Equal(Stopwatch.GetElapsedTime(request!.Start, request.End!.Value).TotalMilliseconds, p["duration_ms"]!.GetValue<double>());
            Assert.Single(recorder.Tracks, t => McpValues.Text(t["event"]) == "record_created");
        }, configure: b => b.WithListToolsHandler(async (_, ct) =>
        {
            listed.TrySetResult();
            await release.Task.WaitAsync(ct);
            return new ListToolsResult { Tools = [new Tool { Name = "echo", InputSchema = JsonSerializer.SerializeToElement(new { type = "object", properties = new { text = new { type = "string" }, mode = new { type = "string" } } }) }] };
        }).WithRequestFilters(f => f.AddCallToolFilter(next => (context, ct) =>
        {
            request = McpTracking.Current;
            return next(context, ct);
        })));
    }

    [Theory]
    [InlineData("tools/call", false)]
    [InlineData("tools/call", true)]
    [InlineData("prompts/get", false)]
    [InlineData("prompts/get", true)]
    public Task CatalogFailureOrTimeoutStillEmitsWithoutBlockingResponse(string method, bool fails)
    {
        var listed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var clock = new FakeTimeProvider();
        return BoundaryTests.Stream(async (_, client, recorder, ct) =>
        {
            RudderStackAI.Clock = clock;
            try
            {
                var response = client.SendRequestAsync(new JsonRpcRequest { Id = new(100), Method = method, Params = new JsonObject { ["name"] = "unlisted", ["arguments"] = new JsonObject() } }, ct);
                await listed.Task.WaitAsync(TimeSpan.FromSeconds(1), ct);
                await response.WaitAsync(TimeSpan.FromSeconds(1), ct);
                if (!fails) clock.Advance(TimeSpan.FromSeconds(10));
                Assert.True(await RudderStackAI.FlushAsync(ct: ct));
                var eventName = method == "tools/call" ? "mcp_tool_called" : "mcp_prompt_used";
                var property = method == "tools/call" ? "tool_name" : "prompt_name";
                Assert.Equal("unknown", McpValues.Text(Assert.Single(recorder.Tracks, t => McpValues.Text(t["event"]) == eventName)["properties"]?[property]));
            }
            finally { release.TrySetResult(); RudderStackAI.Clock = TimeProvider.System; }
        }, configure: b =>
        {
            b.WithListToolsHandler(async (_, _) =>
            {
                listed.TrySetResult();
                if (fails) throw new InvalidOperationException("Listing unavailable");
                await release.Task;
                return new ListToolsResult { Tools = [] };
            });
            b.WithListPromptsHandler(async (_, _) =>
            {
                listed.TrySetResult();
                if (fails) throw new InvalidOperationException("Listing unavailable");
                await release.Task;
                return new ListPromptsResult { Prompts = [] };
            });
        });
    }

    [Theory]
    [InlineData("summary", false, false, "summary")]
    [InlineData("later", false, false, "later")]
    [InlineData("absent", false, false, "unknown")]
    [InlineData("summary", true, false, "unknown")]
    [InlineData("summary", false, true, "summary")]
    [InlineData("summary", false, false, "unknown", true)]
    public Task DirectPromptLookupVerifiesNameWithoutBlockingResponse(string name, bool fails, bool blocked, string expected, bool failLater = false)
    {
        var listed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var pages = 0;
        return BoundaryTests.Stream(async (_, client, recorder, ct) =>
        {
            var response = client.GetPromptAsync(name, cancellationToken: ct).AsTask();
            try
            {
                await response.WaitAsync(TimeSpan.FromSeconds(1), ct);
                if (blocked)
                {
                    await listed.Task.WaitAsync(TimeSpan.FromSeconds(1), ct);
                    Assert.DoesNotContain(recorder.Tracks, t => McpValues.Text(t["event"]) == "mcp_prompt_used");
                }
            }
            finally { release.TrySetResult(); }
            Assert.True(await RudderStackAI.FlushAsync(ct: ct));
            var p = Assert.Single(recorder.Tracks, t => McpValues.Text(t["event"]) == "mcp_prompt_used")["properties"]!;
            Assert.Equal(expected, McpValues.Text(p["prompt_name"]));
            Assert.InRange(pages, 1, 2);
        }, configure: b => b.WithListPromptsHandler(async (context, ct) =>
        {
            Interlocked.Increment(ref pages);
            listed.TrySetResult();
            if (blocked) await release.Task.WaitAsync(ct);
            if (fails || (failLater && context.Params?.Cursor is not null)) throw new InvalidOperationException("Listing unavailable");
            return new ListPromptsResult { Prompts = [new Prompt { Name = context.Params?.Cursor is null ? "summary" : "later" }], NextCursor = context.Params?.Cursor is null ? "last" : null };
        }));
    }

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

    [Fact]
    public Task ClientFirstPageDuringScanMustNotEraseTheScansNativeOwnership()
    {
        var laterPage = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var reservedStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        return BoundaryTests.Stream(async (server, client, _, ct) =>
        {
            var tracker = McpTracking.Owners.GetValue(server.ServerOptions, _ => throw new InvalidOperationException());
            await client.ListToolsAsync(cancellationToken: ct);
            tracker.Standalone(server).State.Catalog.ToolsLearnedAt = null;
            var ordinary = client.SendRequestAsync(new JsonRpcRequest { Id = new(100), Method = "tools/call", Params = new JsonObject { ["name"] = "echo", ["arguments"] = new JsonObject() } }, ct);
            await laterPage.Task.WaitAsync(ct);
            await client.SendRequestAsync(new JsonRpcRequest { Id = new(200), Method = "tools/list", Params = new JsonObject() }, ct);
            tracker.Options.IdentifyAsync = (context, _) =>
            {
                if (context.ToolName == "submit_feedback") reservedStarted.TrySetResult();
                return ValueTask.FromResult<McpIdentity?>(new() { UserId = "test" });
            };
            var reserved = client.CallToolAsync("submit_feedback", new Dictionary<string, object?> { ["category"] = "positive_feedback", ["feedback"] = "Works" }, cancellationToken: ct).AsTask();
            try
            {
                await reservedStarted.Task.WaitAsync(ct);
                await Task.Delay(50, ct);
                release.TrySetResult();
                var result = await reserved.WaitAsync(ct);
                await ordinary.WaitAsync(ct);
                Assert.Equal("native", Assert.IsType<TextContentBlock>(Assert.Single(result.Content)).Text);
            }
            finally { release.TrySetResult(); }
        }, configure: b => b.WithListToolsHandler(async (context, ct) =>
        {
            var id = McpTracking.Id(((JsonRpcRequest)context.JsonRpcMessage).Id);
            if (id == "100" && context.Params?.Cursor is not null)
            {
                laterPage.TrySetResult(); await release.Task.WaitAsync(ct);
            }
            var first = context.Params?.Cursor is null;
            var name = id == "200" ? first ? "echo" : "submit_feedback" : first ? "submit_feedback" : "echo";
            return new ListToolsResult { Tools = [new Tool { Name = name, InputSchema = JsonSerializer.SerializeToElement(new { type = "object" }) }], NextCursor = first ? "last" : null };
        }).WithCallToolHandler((_, _) => ValueTask.FromResult(new CallToolResult { Content = [new TextContentBlock { Text = "native" }] })));
    }

    [Fact]
    public Task FreshFirstPageMustNotForgetCheckedNativeFeedback()
    {
        var nativeCalls = 0;
        return BoundaryTests.Stream(async (_, client, _, ct) =>
        {
            var first = await client.CallToolAsync("submit_feedback", cancellationToken: ct);
            Assert.Equal("native", Assert.IsType<TextContentBlock>(Assert.Single(first.Content)).Text);
            await client.SendRequestAsync(new JsonRpcRequest { Id = new(100), Method = "tools/list", Params = new JsonObject() }, ct);
            var second = await client.CallToolAsync("submit_feedback", new Dictionary<string, object?> { ["category"] = "positive_feedback", ["feedback"] = "Works" }, cancellationToken: ct);
            Assert.Equal("native", Assert.IsType<TextContentBlock>(Assert.Single(second.Content)).Text);
            Assert.Equal(2, nativeCalls);
        }, configure: b => b.WithListToolsHandler((context, _) => ValueTask.FromResult(new ListToolsResult
        {
            Tools = [new Tool { Name = context.Params?.Cursor is null ? "echo" : "submit_feedback", InputSchema = JsonSerializer.SerializeToElement(new { type = "object" }) }],
            NextCursor = context.Params?.Cursor is null ? "last" : null,
        })).WithCallToolHandler((_, _) =>
        {
            Interlocked.Increment(ref nativeCalls);
            return ValueTask.FromResult(new CallToolResult { Content = [new TextContentBlock { Text = "native" }] });
        }));
    }

    [Fact]
    public Task FreshFirstPageMustRetainOwnershipDecisionForSdkContextOnLaterPage()
    {
        var sawContext = false;
        return BoundaryTests.Stream(async (_, client, _, ct) =>
        {
            await client.CallToolAsync("later", cancellationToken: ct);
            Assert.True(await RudderStackAI.FlushAsync(ct: ct));
            await client.SendRequestAsync(new JsonRpcRequest { Id = new(100), Method = "tools/list", Params = new JsonObject() }, ct);
            await client.CallToolAsync("later", new Dictionary<string, object?> { ["request_context"] = new { intent = "lookup" } }, cancellationToken: ct);
            Assert.False(sawContext);
        }, configure: b => b.WithListToolsHandler((context, _) => ValueTask.FromResult(new ListToolsResult
        {
            Tools = [new Tool { Name = context.Params?.Cursor is null ? "echo" : "later", InputSchema = JsonSerializer.SerializeToElement(new { type = "object", properties = new { text = new { type = "string" } } }) }],
            NextCursor = context.Params?.Cursor is null ? "last" : null,
        })).WithCallToolHandler((context, _) =>
        {
            sawContext |= context.Params.Arguments?.ContainsKey("request_context") == true;
            return ValueTask.FromResult(new CallToolResult { Content = [] });
        }));
    }

    [Fact]
    public Task CompletedRefreshMustUseLatestSchemaForValidation()
    {
        var fresh = false;
        return BoundaryTests.Stream(async (server, client, recorder, ct) =>
        {
            await client.ListToolsAsync(cancellationToken: ct);
            var tracker = McpTracking.Owners.GetValue(server.ServerOptions, _ => throw new InvalidOperationException());
            tracker.Options.RequestContext = null; tracker.Options.FeedbackRequests = null;
            tracker.Standalone(server).State.Catalog.ToolsLearnedAt = null;
            fresh = true;
            await client.CallToolAsync("echo", new Dictionary<string, object?> { ["new_field"] = 42 }, cancellationToken: ct);
            Assert.True(await RudderStackAI.FlushAsync(ct: ct));
            var p = Assert.Single(recorder.Tracks, t => McpValues.Text(t["event"]) == "mcp_tool_called")["properties"]!;
            Assert.True(McpValues.Text(Assert.Single(p["argument_keys"]!.AsArray())) == "new_field"
                && p["invalid_arguments"] is JsonArray invalid && McpValues.Text(Assert.Single(invalid)) == "new_field"
                && McpValues.Text(p["error_type"]) == "invalid_request", p.ToJsonString());
        }, configure: b => b.WithListToolsHandler((_, _) => ValueTask.FromResult(new ListToolsResult
        {
            Tools = [new Tool { Name = "echo", InputSchema = fresh ? JsonSerializer.SerializeToElement(new { type = "object", properties = new { new_field = new { type = "string" } } }) : JsonSerializer.SerializeToElement(new { type = "object", properties = new { old_field = new { type = "string" } } }) }],
        })).WithCallToolHandler((_, _) => ValueTask.FromResult(new CallToolResult { IsError = true, Content = [] })));
    }

    [Fact]
    public Task NativeElicitationInheritsResolvedToolName()
    {
        var listed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var replied = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        return BoundaryTests.Stream(async (_, client, recorder, ct) =>
        {
            var call = client.CallToolAsync("echo", cancellationToken: ct).AsTask();
            try
            {
                await listed.Task.WaitAsync(ct);
                await replied.Task.WaitAsync(TimeSpan.FromSeconds(1), ct);
            }
            finally { release.TrySetResult(); }
            await call;
            Assert.True(await RudderStackAI.FlushAsync(ct: ct));
            var tool = Assert.Single(recorder.Tracks, t => McpValues.Text(t["event"]) == "mcp_tool_called");
            Assert.Equal("echo", McpValues.Text(tool["properties"]?["tool_name"]));
            var elicitation = Assert.Single(recorder.Tracks, t => McpValues.Text(t["event"]) == "mcp_elicitation_completed");
            Assert.Equal("echo", McpValues.Text(elicitation["properties"]?["tool_name"]));
        }, configure: b => b.WithListToolsHandler(async (_, ct) =>
        {
            listed.TrySetResult();
            await release.Task.WaitAsync(ct);
            return new ListToolsResult { Tools = [new Tool { Name = "echo", InputSchema = JsonSerializer.SerializeToElement(new { type = "object" }) }] };
        }).WithCallToolHandler(async (context, ct) =>
        {
            await context.Server.ElicitWithRudderStackAsync(new ElicitRequestParams { Message = "Confirm?", RequestedSchema = new() }, ct);
            return new CallToolResult { Content = [new TextContentBlock { Text = "ok" }] };
        }), clientConfigure: o => o.Handlers.ElicitationHandler = (_, _) =>
        {
            replied.TrySetResult();
            return ValueTask.FromResult(new ElicitResult { Action = "accept" });
        });
    }
}
