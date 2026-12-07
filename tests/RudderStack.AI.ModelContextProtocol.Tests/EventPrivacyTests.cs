extern alias Rudder;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Time.Testing;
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
        await client.SendRequestAsync(new global::ModelContextProtocol.Protocol.JsonRpcRequest { Id = new global::ModelContextProtocol.Protocol.RequestId(701), Method = "tools/call", Params = new JsonObject { ["name"] = "echo", ["arguments"] = new JsonObject { ["mode"] = "error", ["text"] = "private-arg", ["request_context"] = new JsonObject { ["call_reason"] = "private-reason" } }, ["_meta"] = new JsonObject { ["sensitive"] = "private-meta" } } }, ct);
        await RudderStackAI.FlushAsync(ct: ct);
        var sink = string.Join("\n", recorder.Tracks.Select(t => t.ToJsonString()));
        Assert.DoesNotContain("private-", sink); Assert.DoesNotContain("jane@example.com", sink); Assert.Equal(0, hookCalls);
        var called = recorder.Tracks.Single(t => McpValues.Text(t["event"]) == "mcp_tool_called")["properties"]!.AsObject();
        Assert.Null(called["call_reason"]); Assert.Null(called["error_message"]);
        Assert.Contains(recorder.Tracks, t => McpValues.Text(t["event"]) == "custom_record");
    });
}
