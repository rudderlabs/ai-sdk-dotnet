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
    }, protocol: protocol, configure: Asks, clientConfigure: o => o.Handlers.ElicitationHandler = async (_, ct) =>
    {
        Assert.True(await RudderStackAI.FlushAsync(ct: ct)); // a 2026-07-28 retry finds its question registered
        return new ElicitResult { Action = "accept" };
    });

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

    [Fact]
    public async Task RequestedFieldsNotSentWhenTheQuestionsWriteFails()
    {
        var recorder = ServerTests.Recorder(); var transport = new FailingElicitationTransport();
        var services = new ServiceCollection(); services.AddLogging();
        ServerTests.Configure(services.AddMcpServer(), recorder, o => o.CaptureContent = true);
        await using var provider = services.BuildServiceProvider();
        await using var server = McpServer.Create(transport, provider.GetRequiredService<IOptions<McpServerOptions>>().Value);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        var running = server.RunAsync(stop.Token);
        await transport.Incoming.Writer.WriteAsync(new JsonRpcRequest { Id = new(1), Method = "initialize", Params = JsonNode.Parse("""{"protocolVersion":"2025-11-25","clientInfo":{"name":"witness","version":"1.0.0"},"capabilities":{"elicitation":{"form":{}}}}""") }, stop.Token);
        await transport.Outgoing.Reader.ReadAsync(stop.Token);
        await transport.Incoming.Writer.WriteAsync(new JsonRpcNotification { Method = "notifications/initialized" }, stop.Token);
        await Assert.ThrowsAsync<IOException>(async () => await server.ElicitWithRudderStackAsync(Ask(), stop.Token));
        Assert.True(await RudderStackAI.FlushAsync(ct: stop.Token));
        var p = Elicitation(recorder);
        Assert.Equal("connection_error", McpValues.Text(p["error_type"]));
        Assert.False(p.ContainsKey("requested_fields"));
        await stop.CancelAsync(); await running;
    }

    private sealed class FailingElicitationTransport : ITransport
    {
        internal Channel<JsonRpcMessage> Incoming { get; } = Channel.CreateUnbounded<JsonRpcMessage>();
        internal Channel<JsonRpcMessage> Outgoing { get; } = Channel.CreateUnbounded<JsonRpcMessage>();
        public string SessionId => "failing-session";
        public ChannelReader<JsonRpcMessage> MessageReader => Incoming.Reader;
        public async Task SendMessageAsync(JsonRpcMessage message, CancellationToken cancellationToken = default)
        {
            await Outgoing.Writer.WriteAsync(message, cancellationToken);
            if (message is JsonRpcRequest { Method: "elicitation/create" }) throw new IOException("write failed");
        }
        public ValueTask DisposeAsync() { Incoming.Writer.TryComplete(); return ValueTask.CompletedTask; }
    }

    [Fact]
    public Task RequestedFieldsWhenTheClientCannotElicit() => BoundaryTests.Stream(async (_, client, recorder, ct) =>
    {
        await client.CallToolAsync("echo", cancellationToken: ct);
        Assert.True(await RudderStackAI.FlushAsync(ct: ct));
        var p = Elicitation(recorder);
        Assert.Equal("invalid_request", McpValues.Text(p["error_type"]));
        Assert.Equal("[\"ok\"]", p["requested_fields"]?.ToJsonString());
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
