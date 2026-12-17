extern alias Rudder;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using RudderStack.AI.Testing;
using RudderStack.AI.TestKit;
using Xunit;
namespace RudderStack.AI.ModelContextProtocol.Tests;

public sealed class EventPrivacyTests
{
    [Fact]
    public Task BlankExplicitEventIdentityUsesCallbackIdentity() => BoundaryTests.Stream(async (server, _, recorder, ct) =>
    {
        var tracking = McpTracking.Owners.GetValue(server.ServerOptions, _ => throw new InvalidOperationException());
        tracking.Options.IdentifyAsync = (_, _) => ValueTask.FromResult<McpIdentity?>(new() { UserId = "fallback-user", AccountId = "fallback-account" });
        server.TrackMcpEventSubscription(new() { Action = "created", SubscriptionId = "identity", EventName = "update", UserId = " ", AccountId = " ", AuthInfo = new() });
        Assert.True(await RudderStackAI.FlushAsync(ct: ct));
        var track = Assert.Single(recorder.Tracks, t => McpValues.Text(t["event"]) == "mcp_event_subscription_changed");
        Assert.Equal("fallback-user", McpValues.Text(track["userId"]));
        Assert.Equal("fallback-account", McpValues.Text(track["properties"]?["account_id"]));
    });

    [Fact]
    public Task EventHelpersNormalizeNamesDeliveryAndOpaqueValues() => BoundaryTests.Stream(async (server, _, recorder, ct) =>
    {
        server.TrackMcpEventSubscription(new() { Action = "created", SubscriptionId = " opaque@example.com ", EventName = " update ", Arguments = new JsonObject { ["jane@example.com"] = 1, ["record"] = 2 } });
        server.TrackMcpEventSubscription(new() { Action = "created", SubscriptionId = " ", EventName = "update" });
        var sender = server.WrapMcpEventSender((_, _) => Task.FromResult(new McpEventDeliveryOutcome { HttpStatus = 204 }));
        await sender(new() { SubscriptionId = " " + new string('S', 300) + " ", EventName = " " + new string('E', 300) + " ", EventId = " " + new string('I', 300) + " " }, ct);
        await sender(new() { SubscriptionId = "s", EventName = " ", EventId = "i" }, ct);
        Assert.True(await RudderStackAI.FlushAsync(ct: ct));
        var subscription = Assert.Single(recorder.Tracks, t => McpValues.Text(t["event"]) == "mcp_event_subscription_changed")["properties"]!;
        Assert.Equal("opaque@example.com", McpValues.Text(subscription["subscription_id"]));
        Assert.Equal("[\"unknown\"]", subscription["argument_keys"]!.ToJsonString());
        var delivery = Assert.Single(recorder.Tracks, t => McpValues.Text(t["properties"]?["event_id"]) != "i" && McpValues.Text(t["event"]) == "mcp_event_delivered")["properties"]!;
        Assert.Equal(new string('S', 256), McpValues.Text(delivery["subscription_id"]));
        Assert.Equal(new string('E', 256), McpValues.Text(delivery["event_name"]));
        Assert.Equal(new string('I', 256), McpValues.Text(delivery["event_id"]));
        Assert.Contains(recorder.Tracks, t => McpValues.Text(t["event"]) == "mcp_event_delivered" && McpValues.Text(t["properties"]?["event_name"]) == "unknown");
    });
    [Fact]
    public Task SubscriptionTenantIsolation() => BoundaryTests.Stream(async (server, _, recorder, ct) =>
    {
        var clock = new FakeTimeProvider(); RudderStackAI.Clock = clock;
        try
        {
            server.TrackMcpEventSubscription(new() { Action = "created", SubscriptionId = "same", EventName = "updated", AccountId = new string('t', 256) + "A", UserId = "same-user", TtlMs = 1000 });
            server.TrackMcpEventSubscription(new() { Action = "created", SubscriptionId = "same", EventName = "updated", AccountId = new string('t', 256) + "B", UserId = "same-user", TtlMs = 2000 });
            clock.Advance(TimeSpan.FromMilliseconds(2000));
            await RudderStackAI.FlushAsync(ct: ct);
            var expired = recorder.Tracks.Where(t => McpValues.Text(t["properties"]?["subscription_action"]) == "expired").ToArray();
            Assert.Equal(2, expired.Length);
        }
        finally { RudderStackAI.Clock = TimeProvider.System; }
    });
    [Fact]
    public Task EventIdentifiersAndLabelsRespectNodeCaps() => BoundaryTests.Stream(async (server, _, recorder, ct) =>
    {
        server.TrackMcpEventSubscription(new() { Action = "callback_failed", SubscriptionId = " " + new string('S', 300) + " ", EventName = " " + new string('E', 300) + " ", DeliveryMode = " " + new string('D', 100) + " ", FailureReason = " " + new string('F', 100) + " " });
        await RudderStackAI.FlushAsync(ct: ct);
        var p = recorder.Tracks.Single(t => McpValues.Text(t["event"]) == "mcp_event_subscription_changed")["properties"]!.AsObject();
        Assert.Equal(new string('S', 256), McpValues.Text(p["subscription_id"]));
        Assert.Equal(new string('E', 256), McpValues.Text(p["event_name"]));
        Assert.Equal(new string('D', 64), McpValues.Text(p["delivery_mode"]));
        Assert.Equal(new string('F', 64), McpValues.Text(p["failure_reason"]));
    });

    [Fact]
    public Task CaptureOffGuardsReservedContentAndRawMetadata() => BoundaryTests.Stream(async (server, client, recorder, ct) =>
    {
        var tracker = McpTracking.Owners.GetValue(server.ServerOptions, _ => throw new InvalidOperationException());
        tracker.Options.CaptureContent = false;
        var hookCalls = 0; tracker.Options.RedactHook = _ => { hookCalls++; throw new InvalidOperationException("must not run"); };
        tracker.Options.EventRules = new Dictionary<string, ToolEventRule> { ["echo"] = new("custom_record") { Properties = (_, _) => new Dictionary<string, object?> { ["promptText"] = "private-prompt", ["feedbackText"] = "private-feedback", ["callReason"] = "private-reason", ["error_message"] = "private-error", ["output_text"] = "private-output", ["input_messages"] = "private-input", ["output_tool_calls"] = "private-call" } } };
        await client.SendRequestAsync(new JsonRpcRequest { Id = new RequestId(701), Method = "tools/call", Params = new JsonObject { ["name"] = "echo", ["arguments"] = new JsonObject { ["mode"] = "error", ["text"] = "private-arg", ["request_context"] = new JsonObject { ["call_reason"] = "private-reason" } }, ["_meta"] = new JsonObject { ["sensitive"] = "private-meta" } } }, ct);
        await RudderStackAI.FlushAsync(ct: ct);
        var sink = string.Join("\n", recorder.Tracks.Select(t => t.ToJsonString()));
        Assert.DoesNotContain("private-", sink); Assert.DoesNotContain("jane@example.com", sink); Assert.Equal(0, hookCalls);
        var called = recorder.Tracks.Single(t => McpValues.Text(t["event"]) == "mcp_tool_called")["properties"]!.AsObject();
        Assert.Null(called["call_reason"]); Assert.Null(called["error_message"]);
        Assert.Contains(recorder.Tracks, t => McpValues.Text(t["event"]) == "custom_record");
    });

    private static ElicitRequestParams Ask() => new()
    {
        Message = "Create the audience secret-question?",
        RequestedSchema = new() { Properties = new Dictionary<string, ElicitRequestParams.PrimitiveSchemaDefinition> { ["ok"] = new ElicitRequestParams.BooleanSchema(), ["ann@example.com"] = new ElicitRequestParams.BooleanSchema() } },
    };
    private static void Asks(IMcpServerBuilder b) => b.WithCallToolHandler(async (context, ct) =>
    {
        await context.Server.ElicitWithRudderStackAsync(Ask(), ct);
        return new CallToolResult { Content = [] };
    });
    private static JsonObject Elicitation(Recorder recorder)
    {
        Assert.DoesNotContain("secret-question", string.Join('\n', recorder.Tracks.Select(t => t.ToJsonString())));
        foreach (var track in recorder.Tracks) Assert.Empty(SchemaValidator.Errors(track));
        return Assert.Single(recorder.Tracks, t => McpValues.Text(t["event"]) == "mcp_elicitation_completed")["properties"]!.AsObject();
    }

    [Theory]
    [InlineData("2025-11-25", "on")]
    [InlineData("2025-11-25", "off")]
    [InlineData("2025-11-25", "call-reason")]
    [InlineData("2026-07-28", "on")]
    [InlineData("2026-07-28", "off")]
    [InlineData("2026-07-28", "call-reason")]
    public Task RequestedFieldsOnlyWithContentCaptureOn(string protocol, string capture) => BoundaryTests.Stream(async (server, client, recorder, ct) =>
    {
        var tracker = McpTracking.Owners.GetValue(server.ServerOptions, _ => throw new InvalidOperationException());
        tracker.Options.CaptureContent = capture switch { "on" => true, "call-reason" => new CaptureContentPolicy { CallReason = true }, _ => null };
        await client.CallToolAsync("echo", cancellationToken: ct);
        Assert.True(await RudderStackAI.FlushAsync(ct: ct));
        var p = Elicitation(recorder);
        Assert.Equal("accept", McpValues.Text(p["elicitation_action"]));
        Assert.Equal(capture == "on" ? "[\"ok\"]" : null, p["requested_fields"]?.ToJsonString());
    }, protocol: protocol, configure: Asks, clientConfigure: o => o.Handlers.ElicitationHandler = (_, _) => ValueTask.FromResult(new ElicitResult { Action = "accept" }));

    [Fact]
    public Task RequestedFieldsKeepOriginalCallOnImmediateRetry()
    {
        var retried = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var originalId = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var safeNames = Enumerable.Range(0, 100).Select(index => $"safe{index:D3}").ToArray();
        return BoundaryTests.Stream(async (_, client, recorder, ct) =>
        {
            await client.CallToolAsync("echo", cancellationToken: ct);
            Assert.True(await RudderStackAI.FlushAsync(ct: ct));
            var p = Elicitation(recorder);
            Assert.Equal(await originalId.Task.WaitAsync(ct), McpValues.Text(p["request_id"]));
            Assert.Equal(safeNames, p["requested_fields"]?.AsArray().Select(McpValues.Text));
        }, protocol: "2026-07-28", configure: b =>
        {
            b.WithCallToolHandler((context, _) =>
            {
                if (context.JsonRpcRequest.Params?["inputResponses"] is JsonObject)
                {
                    retried.TrySetResult();
                    return ValueTask.FromResult(new CallToolResult { Content = [] });
                }
                originalId.TrySetResult(McpValues.RequestId(context.JsonRpcRequest.Id.Id));
                var ask = Ask();
                ask.RequestedSchema!.Properties = safeNames.Concat(Enumerable.Range(0, 1000).Select(index => $"private{index}@example.com"))
                    .ToDictionary(name => name, _ => (ElicitRequestParams.PrimitiveSchemaDefinition)new ElicitRequestParams.BooleanSchema());
                throw new InputRequiredException(new Dictionary<string, InputRequest> { ["ok"] = InputRequest.ForElicitation(ask) }, "immediate");
            });
            b.Services.Configure<McpServerOptions>(o => o.Filters.Message.OutgoingFilters.Add(next => async (context, ct) =>
            {
                await next(context, ct);
                if (context.JsonRpcMessage is JsonRpcResponse response && McpTracking.Wire(response)["result"]?["resultType"]?.GetValue<string>() == "input_required")
                    await retried.Task.WaitAsync(ct);
            }));
        }, clientConfigure: o => o.Handlers.ElicitationHandler = (_, _) => ValueTask.FromResult(new ElicitResult { Action = "accept" }));
    }

    [Theory]
    [InlineData("2025-11-25")]
    [InlineData("2026-07-28")]
    public Task RequestedFieldsNotSentOnceCaptureIsOff(string protocol)
    {
        McpTracking? tracker = null;
        return BoundaryTests.Stream(async (server, client, recorder, ct) =>
        {
            tracker = McpTracking.Owners.GetValue(server.ServerOptions, _ => throw new InvalidOperationException());
            tracker.Options.CaptureContent = true;
            await client.CallToolAsync("echo", cancellationToken: ct);
            Assert.True(await RudderStackAI.FlushAsync(ct: ct));
            Assert.False(Elicitation(recorder).ContainsKey("requested_fields"));
        }, protocol: protocol, configure: Asks, clientConfigure: o => o.Handlers.ElicitationHandler = (_, _) =>
        {
            tracker!.Options.CaptureContent = null;
            return ValueTask.FromResult(new ElicitResult { Action = "accept" });
        });
    }

    [Fact]
    public Task RequestedFieldsUseCaptureAtNativeAnswerBeforeIdentityResolves()
    {
        var identity = new TaskCompletionSource<McpIdentity?>(TaskCreationOptions.RunContinuationsAsynchronously);
        McpTracking? tracking = null;
        return BoundaryTests.Stream(async (server, client, recorder, ct) =>
        {
            tracking = McpTracking.Owners.GetValue(server.ServerOptions, _ => throw new InvalidOperationException());
            tracking.Options.IdentifyAsync = (_, _) => new(identity.Task);
            try
            {
                await client.CallToolAsync("echo", cancellationToken: ct);
                tracking.Options.CaptureContent = true;
            }
            finally { identity.TrySetResult(null); }
            Assert.True(await RudderStackAI.FlushAsync(ct: ct));
            Assert.False(Elicitation(recorder).ContainsKey("requested_fields"));
        }, configure: Asks, clientConfigure: o => o.Handlers.ElicitationHandler = (_, _) =>
        {
            tracking!.Options.CaptureContent = false;
            return ValueTask.FromResult(new ElicitResult { Action = "accept" });
        });
    }

    [Theory]
    [InlineData("2025-11-25")]
    [InlineData("2026-07-28")]
    public Task RequestedFieldsUseTheSchemaAcceptedByTransport(string protocol)
    {
        string[]? received = null;
        return BoundaryTests.Stream(async (_, client, recorder, ct) =>
        {
            await client.CallToolAsync("echo", cancellationToken: ct);
            Assert.Equal("public_field", Assert.Single(received!));
            Assert.True(await RudderStackAI.FlushAsync(ct: ct));
            Assert.Equal("[\"public_field\"]", Elicitation(recorder)["requested_fields"]?.ToJsonString());
        }, protocol: protocol, configure: b =>
        {
            Asks(b);
            b.Services.PostConfigure<McpServerOptions>(o => o.Filters.Message.OutgoingFilters.Add(next => async (context, ct) =>
            {
                if (context.JsonRpcMessage is JsonRpcResponse response && McpTracking.Wire(response)["result"] is JsonObject result &&
                    result["inputRequests"] is JsonObject { Count: 1 } inputs && inputs.Single().Value?["params"]?["requestedSchema"] is JsonObject inputSchema)
                {
                    var original = response.Result;
                    ReplaceRequestedFields(inputSchema);
                    response.Result = result;
                    await next(context, ct);
                    response.Result = original;
                    return;
                }
                if (context.JsonRpcMessage is JsonRpcRequest { Method: "elicitation/create" } request && request.Params?["requestedSchema"] is JsonObject schema)
                {
                    var original = schema["properties"];
                    ReplaceRequestedFields(schema);
                    await next(context, ct);
                    schema["properties"] = original;
                }
                else
                {
                    await next(context, ct);
                }
            }));
        }, clientConfigure: o => o.Handlers.ElicitationHandler = (request, _) =>
        {
            received = [.. request!.RequestedSchema!.Properties!.Keys];
            return ValueTask.FromResult(new ElicitResult { Action = "accept" });
        });
    }

    private static void ReplaceRequestedFields(JsonObject schema) => schema["properties"] = new JsonObject { ["public_field"] = new JsonObject { ["type"] = "boolean" } };

    [Fact]
    public Task RequestedFieldsLeftOutForCallsUnderOneKeyAndCallsAfterThem()
    {
        global::ModelContextProtocol.Client.McpClient? caller = null;
        CancellationToken testCt = default;
        var asked = 0;
        Task? charlie = null;
        var charlieAsked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var alphaDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        return BoundaryTests.Stream(async (server, client, recorder, ct) =>
        {
            McpTracking.Owners.GetValue(server.ServerOptions, _ => throw new InvalidOperationException()).Options.CaptureContent = true;
            (caller, testCt) = (client, ct);
            await client.CallToolAsync("echo", cancellationToken: ct);
            alphaDone.SetResult();
            await charlie!;
            Assert.True(await RudderStackAI.FlushAsync(ct: ct));
            var completed = recorder.Tracks.Where(t => McpValues.Text(t["event"]) == "mcp_elicitation_completed").ToArray();
            Assert.Equal(3, completed.Length);
            Assert.All(completed, t => Assert.False(t["properties"]!.AsObject().ContainsKey("requested_fields")));
        }, protocol: "2026-07-28", configure: b => b.WithCallToolHandler((context, _) => context.Params?.InputResponses is null
            ? throw new InputRequiredException(new Dictionary<string, InputRequest> { ["ok"] = InputRequest.ForElicitation(Ask()) }, "state-1")
            : ValueTask.FromResult(new CallToolResult { Content = [] })),
        clientConfigure: o => o.Handlers.ElicitationHandler = async (_, _) =>
        {
            Assert.True(await RudderStackAI.FlushAsync(ct: testCt)); // the question's continuation is registered
            switch (Interlocked.Increment(ref asked))
            {
                case 1: // Bravo waits under Alpha's key and retries first; Charlie asks before Alpha retries.
                    await caller!.CallToolAsync("echo", cancellationToken: testCt);
                    charlie = caller.CallToolAsync("echo", cancellationToken: testCt).AsTask();
                    await charlieAsked.Task.WaitAsync(testCt);
                    break;
                case 3:
                    charlieAsked.SetResult();
                    await alphaDone.Task.WaitAsync(testCt);
                    break;
            }
            return new ElicitResult { Action = "decline" };
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RequestedFieldsNotSentWhenTheQuestionsWriteFails(bool endSession)
    {
        var recorder = ServerTests.Recorder(); var transport = new FailingElicitationTransport();
        var services = new ServiceCollection(); services.AddLogging();
        var initialized = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        ServerTests.Configure(services.AddMcpServer(), recorder, o => o.CaptureContent = true);
        services.Configure<McpServerOptions>(o => o.Filters.Message.IncomingFilters.Add(next => async (context, ct) =>
        {
            await next(context, ct);
            if (context.JsonRpcMessage is JsonRpcNotification { Method: "notifications/initialized" }) initialized.TrySetResult();
        }));
        await using var provider = services.BuildServiceProvider();
        await using var server = McpServer.Create(transport, provider.GetRequiredService<IOptions<McpServerOptions>>().Value);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        var running = server.RunAsync(stop.Token);
        await transport.Incoming.Writer.WriteAsync(new JsonRpcRequest { Id = new(1), Method = "initialize", Params = JsonNode.Parse("""{"protocolVersion":"2025-11-25","clientInfo":{"name":"witness","version":"1.0.0"},"capabilities":{"elicitation":{"form":{}}}}""") }, stop.Token);
        await transport.Outgoing.Reader.ReadAsync(stop.Token);
        await transport.Incoming.Writer.WriteAsync(new JsonRpcNotification { Method = "notifications/initialized" }, stop.Token);
        await initialized.Task.WaitAsync(stop.Token);
        var asking = server.ElicitWithRudderStackAsync(Ask(), TestContext.Current.CancellationToken).AsTask();
        await transport.Outgoing.Reader.ReadAsync(stop.Token);
        try
        {
            if (endSession)
            {
                await stop.CancelAsync();
                Assert.True(await RudderStackAI.FlushAsync(ct: TestContext.Current.CancellationToken));
                Assert.Equal("cancelled", McpValues.Text(Elicitation(recorder)["error_type"]));
            }
        }
        finally { transport.Release.TrySetResult(); }
        await Assert.ThrowsAsync<IOException>(async () => await asking);
        Assert.True(await RudderStackAI.FlushAsync(ct: TestContext.Current.CancellationToken));
        var p = Elicitation(recorder);
        Assert.Equal(endSession ? "cancelled" : "connection_error", McpValues.Text(p["error_type"]));
        Assert.False(p.ContainsKey("requested_fields"));
        await stop.CancelAsync(); await running;
    }

    private sealed class FailingElicitationTransport : ITransport
    {
        internal Channel<JsonRpcMessage> Incoming { get; } = Channel.CreateUnbounded<JsonRpcMessage>();
        internal Channel<JsonRpcMessage> Outgoing { get; } = Channel.CreateUnbounded<JsonRpcMessage>();
        internal TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public string SessionId => "failing-session";
        public ChannelReader<JsonRpcMessage> MessageReader => Incoming.Reader;
        public async Task SendMessageAsync(JsonRpcMessage message, CancellationToken cancellationToken = default)
        {
            await Outgoing.Writer.WriteAsync(message, cancellationToken);
            if (message is JsonRpcRequest { Method: "elicitation/create" })
            {
                await Release.Task;
                throw new IOException("write failed");
            }
        }
        public ValueTask DisposeAsync() { Incoming.Writer.TryComplete(); return ValueTask.CompletedTask; }
    }

    private static ValueTask<McpTracking.Request?> InputCall(McpTracking tracking, McpServer server, int id, string? state, CancellationToken ct, string key = "ok")
    {
        var pars = new JsonObject { ["name"] = "echo" };
        if (state is not null)
        {
            pars["requestState"] = state;
            pars["inputResponses"] = new JsonObject { [key] = new JsonObject { ["action"] = "accept" } };
        }
        return tracking.BeforeIncoming(new(server, new JsonRpcRequest { Id = new(id), Method = "tools/call", Params = pars }), ct);
    }

    private static JsonRpcResponse InputQuestion(int id, string state) => new()
    {
        Id = new(id),
        Result = new JsonObject
        {
            ["resultType"] = "input_required",
            ["requestState"] = state,
            ["inputRequests"] = JsonNode.Parse("""{"ok":{"method":"elicitation/create","params":{"requestedSchema":{"type":"object","properties":{"ok":{"type":"boolean"}}}}}}"""),
        },
    };

    private static async Task<McpTracking.Request> RegisterQuestion(McpTracking tracking, McpServer server, int id, string state, CancellationToken ct)
    {
        var request = (await InputCall(tracking, server, id, null, ct))!;
        McpTracking.OutgoingFinished(tracking.BeforeOutgoing(new(server, InputQuestion(id, state))), true);
        return request;
    }

    private static async Task RetryQuestion(McpTracking tracking, McpServer server, int id, string state, CancellationToken ct, string key = "ok")
    {
        var request = (await InputCall(tracking, server, id, state, ct, key))!;
        await request.Ready.WaitAsync(ct);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task RequestedFieldsDoNotReRegisterAConsumedKeyAfterFiltering(bool removeOther)
    {
        var sent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        return BoundaryTests.Stream(async (server, _, recorder, ct) =>
        {
            var tracking = McpTracking.Owners.GetValue(server.ServerOptions, _ => throw new InvalidOperationException());
            var original = (await InputCall(tracking, server, 101, null, ct))!;
            await original.Ready.WaitAsync(ct);
            var question = InputQuestion(101, "changed-schema");
            var requests = question.Result!["inputRequests"]!.AsObject();
            if (removeOther) requests["other"] = requests["ok"]!.DeepClone();
            var writing = server.SendMessageAsync(question, ct);
            try
            {
                await sent.Task.WaitAsync(ct);
                await RetryQuestion(tracking, server, 102, "changed-schema", ct);
            }
            finally { release.TrySetResult(); }
            await writing;
            Assert.True(await RudderStackAI.FlushAsync(ct: ct));
            var first = Elicitation(recorder);
            Assert.Equal("101", McpValues.Text(first["request_id"]));
            Assert.Equal(removeOther ? "[\"ok\"]" : "[\"public_field\"]", first["requested_fields"]?.ToJsonString());
            await RetryQuestion(tracking, server, 103, "changed-schema", ct);
            if (removeOther) await RetryQuestion(tracking, server, 104, "changed-schema", ct, "other");
            Assert.True(await RudderStackAI.FlushAsync(ct: ct));
            var replies = recorder.Tracks.Where(t => McpValues.Text(t["event"]) == "mcp_elicitation_completed").ToArray();
            Assert.Equal(removeOther ? 3 : 2, replies.Length);
            Assert.All(replies.Skip(1), reply =>
            {
                Assert.False(reply["properties"]!.AsObject().ContainsKey("request_id"));
                Assert.False(reply["properties"]!.AsObject().ContainsKey("requested_fields"));
            });
        }, protocol: "2026-07-28", configure: b => b.Services.Configure<McpServerOptions>(o => o.Filters.Message.OutgoingFilters.Add(next => async (context, ct) =>
        {
            if (context.JsonRpcMessage is JsonRpcResponse response && response.Id == new RequestId(101))
            {
                var requests = response.Result!["inputRequests"]!.AsObject();
                if (removeOther) requests.Remove("other");
                else ReplaceRequestedFields(requests["ok"]!["params"]!["requestedSchema"]!.AsObject());
                await next(context, ct);
                sent.TrySetResult();
                await release.Task.WaitAsync(ct);
            }
            else
            {
                await next(context, ct);
            }
        })));
    }

    [Fact]
    public Task RequestedFieldsSuppressOverlapWithAKeyAddedByAnOutgoingFilter()
    {
        const string state = "added-key-overlap";
        var sent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        return BoundaryTests.Stream(async (server, _, recorder, ct) =>
        {
            var tracking = McpTracking.Owners.GetValue(server.ServerOptions, _ => throw new InvalidOperationException());
            var pending = await RegisterQuestion(tracking, server, 100, state, ct);
            await pending.Done.Task.WaitAsync(ct);
            var original = (await InputCall(tracking, server, 101, null, ct))!;
            await original.Ready.WaitAsync(ct);
            var question = InputQuestion(101, state);
            var requests = question.Result!["inputRequests"]!.AsObject();
            requests["other"] = requests["ok"]!.DeepClone();
            requests.Remove("ok");
            var writing = server.SendMessageAsync(question, ct);
            try
            {
                await sent.Task.WaitAsync(ct);
                await RetryQuestion(tracking, server, 102, state, ct);
            }
            finally { release.TrySetResult(); }
            await writing;
            await RetryQuestion(tracking, server, 103, state, ct);
            Assert.True(await RudderStackAI.FlushAsync(ct: ct));
            var replies = recorder.Tracks.Where(t => McpValues.Text(t["event"]) == "mcp_elicitation_completed").ToArray();
            Assert.Equal(2, replies.Length);
            Assert.All(replies, reply => Assert.False(reply["properties"]!.AsObject().ContainsKey("requested_fields")));
        }, protocol: "2026-07-28", configure: b => b.Services.Configure<McpServerOptions>(o => o.Filters.Message.OutgoingFilters.Add(next => async (context, ct) =>
        {
            if (context.JsonRpcMessage is JsonRpcResponse response && response.Id == new RequestId(101))
            {
                var requests = response.Result!["inputRequests"]!.AsObject();
                requests["ok"] = requests["other"]!.DeepClone();
                ReplaceRequestedFields(requests["ok"]!["params"]!["requestedSchema"]!.AsObject());
                await next(context, ct);
                sent.TrySetResult();
                await release.Task.WaitAsync(ct);
            }
            else
            {
                await next(context, ct);
            }
        })));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task RequestedFieldsNotSentWhenInputRequiredWriteFailsOrTimesOut(bool timeout)
    {
        var attempted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        return BoundaryTests.Stream(async (server, _, recorder, ct) =>
        {
            var tracking = McpTracking.Owners.GetValue(server.ServerOptions, _ => throw new InvalidOperationException());
            tracking.Options.CaptureContent = true;
            var clock = new FakeTimeProvider();
            RudderStackAI.Clock = clock;
            var question = (await InputCall(tracking, server, 101, null, ct))!;
            var writing = server.SendMessageAsync(InputQuestion(101, "write"), ct);
            try
            {
                await attempted.Task.WaitAsync(ct);
                if (timeout)
                {
                    clock.Advance(TimeSpan.FromSeconds(10));
                    await question.Done.Task.WaitAsync(ct);
                    release.TrySetResult();
                    await writing;
                }
                else
                {
                    await Assert.ThrowsAsync<IOException>(async () => await writing);
                }
                await RetryQuestion(tracking, server, 102, "write", ct);
                Assert.True(await RudderStackAI.FlushAsync(ct: ct));
                var p = Elicitation(recorder);
                Assert.Equal("101", McpValues.Text(p["request_id"]));
                Assert.False(p.ContainsKey("requested_fields"));
            }
            finally { release.TrySetResult(); RudderStackAI.Clock = TimeProvider.System; }
        }, protocol: "2026-07-28", configure: b => b.Services.Configure<McpServerOptions>(o => o.Filters.Message.OutgoingFilters.Add(next => async (context, ct) =>
        {
            if (context.JsonRpcMessage is JsonRpcResponse response && response.Id == new RequestId(101))
            {
                attempted.TrySetResult();
                if (!timeout) throw new IOException("write failed");
                await release.Task.WaitAsync(ct);
            }
            await next(context, ct);
        })));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task RequestedFieldsUseCaptureBeforeIdentityResolves(bool atRetry) => BoundaryTests.Stream(async (server, _, recorder, ct) =>
    {
        var tracking = McpTracking.Owners.GetValue(server.ServerOptions, _ => throw new InvalidOperationException());
        var identity = new TaskCompletionSource<McpIdentity?>(TaskCreationOptions.RunContinuationsAsynchronously);
        tracking.Options.IdentifyAsync = (_, _) => ValueTask.FromResult<McpIdentity?>(null);
        tracking.Options.CaptureContent = atRetry;
        if (!atRetry) tracking.Options.IdentifyAsync = (_, _) => new(identity.Task);
        var original = await RegisterQuestion(tracking, server, 101, "capture", ct);
        if (!atRetry)
        {
            tracking.Options.CaptureContent = true;
            identity.SetResult(null);
        }
        await original.Done.Task.WaitAsync(ct);
        if (atRetry)
        {
            tracking.Options.CaptureContent = false;
            tracking.Options.IdentifyAsync = (_, _) => new(identity.Task);
        }
        var retry = (await InputCall(tracking, server, 102, "capture", ct))!;
        tracking.Options.CaptureContent = true;
        identity.TrySetResult(null);
        await retry.Ready.WaitAsync(ct);
        Assert.True(await RudderStackAI.FlushAsync(ct: ct));
        var p = Elicitation(recorder);
        Assert.Equal("101", McpValues.Text(p["request_id"]));
        Assert.False(p.ContainsKey("requested_fields"));
    }, protocol: "2026-07-28");

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task RequestedFieldsSuppressOverlapWithUnresolvedIdentity(bool unresolvedFirst) => BoundaryTests.Stream(async (server, _, recorder, ct) =>
    {
        var tracking = McpTracking.Owners.GetValue(server.ServerOptions, _ => throw new InvalidOperationException());
        tracking.Options.CaptureContent = true;
        var identity = new TaskCompletionSource<McpIdentity?>(TaskCreationOptions.RunContinuationsAsynchronously);
        tracking.Options.IdentifyAsync = null;
        if (!unresolvedFirst) await RegisterQuestion(tracking, server, 101, "overlap", ct);
        tracking.Options.IdentifyAsync = (_, _) => new(identity.Task);
        var pending = await RegisterQuestion(tracking, server, 102, "overlap", ct);
        tracking.Options.IdentifyAsync = null;
        if (unresolvedFirst) await RegisterQuestion(tracking, server, 101, "overlap", ct);
        await RetryQuestion(tracking, server, 103, "overlap", ct);
        identity.SetResult(null);
        await pending.Done.Task.WaitAsync(ct);
        await RetryQuestion(tracking, server, 104, "overlap", ct);
        Assert.True(await RudderStackAI.FlushAsync(ct: ct));
        var events = recorder.Tracks.Where(track => McpValues.Text(track["event"]) == "mcp_elicitation_completed").Select(track => track["properties"]!.AsObject()).ToArray();
        Assert.Collection(events, first => Assert.Equal("101", McpValues.Text(first["request_id"])), second => Assert.Equal("102", McpValues.Text(second["request_id"])));
        Assert.All(events, p => Assert.False(p.ContainsKey("requested_fields")));
    }, protocol: "2026-07-28");

    [Theory]
    [InlineData("pending")]
    [InlineData("shared")]
    [InlineData("expired")]
    public Task RequestedFieldsWaitAnHourAfterCapacityEviction(string eviction) => BoundaryTests.Stream(async (server, _, recorder, ct) =>
    {
        var tracking = McpTracking.Owners.GetValue(server.ServerOptions, _ => throw new InvalidOperationException());
        tracking.Options.CaptureContent = true;
        tracking.Standalone(server).State.ContinuationLimit = 2;
        var clock = new FakeTimeProvider();
        RudderStackAI.Clock = clock;
        try
        {
            for (var index = 0; index < 3; index++)
            {
                var state = $"evict-{index}";
                await RegisterQuestion(tracking, server, 110 + index, state, ct);
                if (eviction == "expired" && index == 1) clock.Advance(TimeSpan.FromHours(1));
                if (eviction != "shared") continue;
                await RegisterQuestion(tracking, server, 120 + index, state, ct);
                await RetryQuestion(tracking, server, 130 + index, state, ct);
            }
            if (eviction == "pending") await RetryQuestion(tracking, server, 200, "evict-1", ct);
            await RegisterQuestion(tracking, server, 201, "fresh", ct);
            await RetryQuestion(tracking, server, 202, "fresh", ct);
            // A retry's event is built after the call returns, and masking its names reads the clock; finish before it moves.
            Assert.True(await RudderStackAI.FlushAsync(ct: ct));
            clock.Advance(TimeSpan.FromHours(1));
            await RegisterQuestion(tracking, server, 203, "fresh", ct);
            await RetryQuestion(tracking, server, 204, "fresh", ct);
            Assert.True(await RudderStackAI.FlushAsync(ct: ct));
            JsonNode? Fields(string id) => Assert.Single(recorder.Tracks, track => McpValues.Text(track["event"]) == "mcp_elicitation_completed" && McpValues.Text(track["properties"]?["request_id"]) == id)["properties"]?["requested_fields"];
            if (eviction == "pending") Assert.Null(Fields("111"));
            Assert.Equal(eviction == "expired" ? "[\"ok\"]" : null, Fields("201")?.ToJsonString());
            Assert.Equal("[\"ok\"]", Fields("203")?.ToJsonString());
        }
        finally { RudderStackAI.Clock = TimeProvider.System; }
    }, protocol: "2026-07-28");

    [Fact]
    public Task RequestedFieldsWhenTheClientCannotElicit() => BoundaryTests.Stream(async (_, client, recorder, ct) =>
    {
        await client.CallToolAsync("echo", cancellationToken: ct);
        Assert.True(await RudderStackAI.FlushAsync(ct: ct));
        var p = Elicitation(recorder);
        Assert.Equal("invalid_request", McpValues.Text(p["error_type"]));
        Assert.False(p.ContainsKey("requested_fields"));
    }, elicit: false, configure: Asks);

    [Fact]
    public Task RequestedFieldsWhenTheServerGivesUp()
    {
        var sent = new TaskCompletionSource<RequestId>(TaskCreationOptions.RunContinuationsAsynchronously);
        return BoundaryTests.Stream(async (server, _, recorder, ct) =>
        {
            using var cancel = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var pending = server.ElicitWithRudderStackAsync(Ask(), cancel.Token).AsTask();
            var id = await sent.Task.WaitAsync(ct);
            await server.SendMessageAsync(new JsonRpcNotification { Method = "notifications/cancelled", Params = new JsonObject { ["requestId"] = JsonNode.Parse(McpTracking.Id(id)), ["reason"] = "Request timed out" } }, ct);
            await cancel.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await pending);
            Assert.True(await RudderStackAI.FlushAsync(ct: ct));
            var p = Elicitation(recorder);
            Assert.Equal("timeout", McpValues.Text(p["error_type"]));
            Assert.Equal("[\"ok\"]", p["requested_fields"]?.ToJsonString());
        }, configure: b => b.Services.Configure<McpServerOptions>(o => o.Filters.Message.OutgoingFilters.Add(next => async (context, ct) =>
        {
            await next(context, ct);
            if (context.JsonRpcMessage is JsonRpcRequest { Method: "elicitation/create" } request) sent.TrySetResult(request.Id);
        })), clientConfigure: o => o.Handlers.ElicitationHandler = async (_, ct) =>
        {
            await Task.Delay(Timeout.Infinite, ct);
            return new ElicitResult { Action = "cancel" };
        });
    }
}
