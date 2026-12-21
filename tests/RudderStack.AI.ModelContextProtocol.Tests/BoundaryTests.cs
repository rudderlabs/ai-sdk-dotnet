extern alias Rudder;

using System.IO.Pipelines;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using RudderStack.AI.Testing;
using RudderStack.AI.TestKit;
using Xunit;

namespace RudderStack.AI.ModelContextProtocol.Tests;

public sealed class BoundaryTests
{
    internal static async Task Stream(Func<McpServer, McpClient, Recorder, CancellationToken, Task> run, bool elicit = true, string protocol = "2025-11-25", Action<IMcpServerBuilder>? configure = null, Action<McpClientOptions>? clientConfigure = null)
    {
        var recorder = ServerTests.Recorder(); var toServer = new Pipe(); var toClient = new Pipe();
        var services = new ServiceCollection(); services.AddLogging();
        var builder = ServerTests.Configure(services.AddMcpServer(o => o.ServerInfo = new() { Name = "boundary", Version = "1.0.0" }).WithStreamServerTransport(toServer.Reader.AsStream(), toClient.Writer.AsStream()), recorder);
        configure?.Invoke(builder);
        await using var provider = services.BuildServiceProvider();
        var server = provider.GetRequiredService<McpServer>();
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        stop.CancelAfter(TimeSpan.FromSeconds(15));
        var running = server.RunAsync(stop.Token);
        var options = ServerTests.ClientOptions(elicit); options.ProtocolVersion = protocol; clientConfigure?.Invoke(options);
        await using var client = await McpClient.CreateAsync(new StreamClientTransport(toServer.Writer.AsStream(), toClient.Reader.AsStream()), options, cancellationToken: stop.Token);
        try { await run(server, client, recorder, stop.Token); }
        finally { await stop.CancelAsync(); await running; }
    }
    private static JsonObject Properties(Recorder recorder, string name) => Assert.Single(recorder.Tracks, t => McpValues.Text(t["event"]) == name)["properties"]!.AsObject();
    private static async Task Flush(CancellationToken ct) => Assert.True(await RudderStackAI.FlushAsync(ct: ct));

    [Fact]
    public Task CancellationEmitsWithoutAProtocolResponse()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        return Stream(async (_, client, recorder, ct) =>
        {
            using var cancel = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var pending = client.SendRequestAsync(new JsonRpcRequest { Id = new RequestId(100), Method = "tools/call", Params = new JsonObject { ["name"] = "echo", ["arguments"] = new JsonObject { ["mode"] = "wait" } } }, cancel.Token);
            await started.Task.WaitAsync(ct);
            await client.SendMessageAsync(new JsonRpcNotification { Method = "notifications/cancelled", Params = new JsonObject { ["requestId"] = 100 } }, ct);
            await cancel.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await pending);
            for (var i = 0; i < 100 && !recorder.Tracks.Any(t => McpValues.Text(t["event"]) == "mcp_tool_called"); i++) await Task.Delay(10, ct);
            await Flush(ct);
            var p = Properties(recorder, "mcp_tool_called");
            Assert.Equal("cancelled", McpValues.Text(p["error_type"]));
            Assert.NotNull(p["time_to_cancel_ms"]); Assert.Null(p["duration_ms"]);
        }, configure: b => b.WithRequestFilters(f => f.AddCallToolFilter(next => (context, ct) =>
        {
            started.TrySetResult();
            return next(context, ct);
        })));
    }
    [Fact]
    public Task LocalElicitationRejectionIsTracked() => Stream(async (_, client, recorder, ct) =>
    {
        await client.CallToolAsync("echo", new Dictionary<string, object?> { ["mode"] = "elicit" }, cancellationToken: ct);
        await Flush(ct);
        var p = Properties(recorder, "mcp_elicitation_completed");
        Assert.Equal("cancel", McpValues.Text(p["elicitation_action"])); Assert.Equal("invalid_request", McpValues.Text(p["error_type"]));
    }, elicit: false);

    [Fact]
    public Task RewrapReplacesOptionsAndPreservesUserFilters() => Stream(async (_, client, recorder, ct) =>
    {
        await client.CallToolAsync("echo", cancellationToken: ct); await Flush(ct);
        var p = Properties(recorder, "mcp_tool_called"); Assert.Equal("replaced", McpValues.Text(p["server_name"]));
    }, configure: b =>
    {
        var original = ((McpTracking)b.Services.Single(s => s.ServiceType == typeof(McpTracking)).ImplementationInstance!).Options.Analytics;
        b.WithRudderStack(o => { o.ServerName = "discarded"; });
        b.WithRudderStack(o => { o.ServerName = "replaced"; o.Analytics = original; });
        b.WithRequestFilters(f => f.AddCallToolFilter(next => async (context, token) =>
        {
            Assert.Equal("echo", context.Params!.Name);
            return await next(context, token);
        }));
    });

    [Fact]
    public Task StandaloneElicitationAndNativeCancellation() => Stream(async (server, _, recorder, ct) =>
    {
        await server.ElicitWithRudderStackAsync(new ElicitRequestParams { Message = "Confirm?", RequestedSchema = new() }, ct);
        await Flush(ct);
        var accepted = Properties(recorder, "mcp_elicitation_completed");
        Assert.Equal("accept", McpValues.Text(accepted["elicitation_action"]));
        Assert.Null(accepted["tool_name"]); Assert.Null(accepted["request_id"]);
        var tracking = McpTracking.Owners.GetValue(server.ServerOptions, _ => throw new InvalidOperationException());
        var context = new global::ModelContextProtocol.Server.MessageContext(server, new JsonRpcRequest { Id = new RequestId(500), Method = "elicitation/create", Params = new JsonObject() });
        var sent = tracking.BeforeOutgoing(context); McpTracking.OutgoingFinished(sent, true);
        context.JsonRpcMessage = new JsonRpcNotification { Method = "notifications/cancelled", Params = new JsonObject { ["requestId"] = 500, ["reason"] = "Request timed out" } };
        tracking.BeforeOutgoing(context);
        await Flush(ct);
        Assert.Contains(recorder.Tracks, t => McpValues.Text(t["properties"]?["error_type"]) == "timeout" && McpValues.Text(t["event"]) == "mcp_elicitation_completed");
        foreach (var track in recorder.Tracks) Assert.Empty(SchemaValidator.Errors(track));
    });

    [Fact]
    public Task FeedbackRefusalEmitsNoSubmission() => Stream(async (_, client, recorder, ct) =>
    {
        var refused = await client.CallToolAsync("submit_feedback", new Dictionary<string, object?> { ["category"] = "feature_request", ["feedback"] = " " }, cancellationToken: ct);
        Assert.True(refused.IsError); await Flush(ct);
        Assert.DoesNotContain(recorder.Tracks, t => McpValues.Text(t["event"]) == "mcp_feedback_submitted" || McpValues.Text(t["event"]) == "mcp_tool_called");
    });

    [Fact]
    public Task DeprecatedCapabilityIsAnMcpEvent() => Stream(async (server, client, recorder, ct) =>
    {
        var tracking = McpTracking.Owners.GetValue(server.ServerOptions, _ => throw new InvalidOperationException());
        tracking.Options.FeedbackRequests = null;
#pragma warning disable CS0618
        tracking.Options.CapabilityRequests = new() { Capabilities = ["export"] };
#pragma warning restore CS0618
        var tools = await client.ListToolsAsync(cancellationToken: ct); Assert.Contains(tools, t => t.Name == "request_capability");
        await client.CallToolAsync("request_capability", new Dictionary<string, object?> { ["capability"] = "unlisted", ["detail"] = "Export for jane@example.com" }, cancellationToken: ct);
        await Flush(ct);
        var p = Properties(recorder, "mcp_capability_requested"); Assert.Equal("other", McpValues.Text(p["capability"])); Assert.Equal("Export for [email]", McpValues.Text(p["capability_detail"]));
        Assert.DoesNotContain(recorder.Tracks, t => McpValues.Text(t["event"]) == "mcp_tool_called");
        foreach (var track in recorder.Tracks) Assert.Empty(SchemaValidator.Errors(track));
    });

    [Fact]
    public Task RetryCountersUseOriginalArgumentsAndInteractionScope() => Stream(async (_, client, recorder, ct) =>
    {
        for (var i = 0; i < 2; i++) await client.SendRequestAsync(new JsonRpcRequest { Id = new RequestId(100 + i), Method = "tools/call", Params = new JsonObject { ["name"] = "echo", ["arguments"] = new JsonObject { ["text"] = "same" }, ["_meta"] = new JsonObject { ["com.rudderstack/interaction_id"] = "ca761232-ed42-11ce-bacd-00aa0057b223" } } }, ct);
        await Flush(ct);
        var events = recorder.Tracks.Where(t => McpValues.Text(t["event"]) == "mcp_tool_called").Select(t => t["properties"]!.AsObject()).OrderBy(p => p["call_index"]!.GetValue<int>()).ToArray();
        Assert.Equal(2, events.Length); Assert.Equal(0, events[0]["retry_count"]!.GetValue<int>()); Assert.Equal(1, events[1]["retry_count"]!.GetValue<int>());
        Assert.NotNull(events[1]["ms_since_previous_call"]);
    });

    [Fact]
    public Task SubscriptionRefreshAndLongLifetime() => Stream(async (server, _, recorder, ct) =>
    {
        var clock = new Microsoft.Extensions.Time.Testing.FakeTimeProvider(); RudderStackAI.Clock = clock;
        var change = new McpSubscriptionChange { Action = "created", SubscriptionId = "refresh", EventName = "updated", TtlMs = 1000, ResumedFromCursor = true };
        server.TrackMcpEventSubscription(change); clock.Advance(TimeSpan.FromMilliseconds(500));
        server.TrackMcpEventSubscription(change with { Action = "refreshed", TtlMs = 2000 }); clock.Advance(TimeSpan.FromMilliseconds(500));
        await Flush(ct);
        Assert.DoesNotContain(recorder.Tracks, t => McpValues.Text(t["properties"]?["subscription_action"]) == "expired");
        clock.Advance(TimeSpan.FromMilliseconds(1500));
        await Flush(ct);
        var expired = Assert.Single(recorder.Tracks, t => McpValues.Text(t["properties"]?["subscription_action"]) == "expired")["properties"]!.AsObject();
        Assert.Null(expired["resumed_from_cursor"]); Assert.Null(expired["ttl_ms"]);
        server.TrackMcpEventSubscription(change with { SubscriptionId = "long", TtlMs = (long)int.MaxValue + 1000 });
        clock.Advance(TimeSpan.FromMilliseconds(int.MaxValue)); await Flush(ct);
        Assert.DoesNotContain(recorder.Tracks, t => McpValues.Text(t["properties"]?["subscription_id"]) == "long" && McpValues.Text(t["properties"]?["subscription_action"]) == "expired");
        clock.Advance(TimeSpan.FromMilliseconds(1000)); await Flush(ct);
        Assert.Contains(recorder.Tracks, t => McpValues.Text(t["properties"]?["subscription_id"]) == "long" && McpValues.Text(t["properties"]?["subscription_action"]) == "expired");
        foreach (var track in recorder.Tracks) Assert.Empty(SchemaValidator.Errors(track));
        RudderStackAI.Clock = TimeProvider.System;
    });

    [Fact]
    public Task NativeNamesWinOverInjectedSchemasAndFeedback() => Stream(async (_, client, recorder, ct) =>
    {
        var tools = await client.ListToolsAsync(cancellationToken: ct);
        Assert.Equal(2, tools.Count);
        await client.CallToolAsync("echo", new Dictionary<string, object?> { ["request_context"] = new { native = "kept" } }, cancellationToken: ct);
        await client.CallToolAsync("submit_feedback", cancellationToken: ct); await Flush(ct);
        Assert.Equal(2, recorder.Tracks.Count(t => McpValues.Text(t["event"]) == "mcp_tool_called"));
        Assert.DoesNotContain(recorder.Tracks, t => McpValues.Text(t["event"]) == "mcp_feedback_submitted");
    }, configure: b => b.WithListToolsHandler((_, _) => ValueTask.FromResult(new ListToolsResult { Tools = [new Tool { Name = "echo", InputSchema = System.Text.Json.JsonSerializer.SerializeToElement(new { type = "object", properties = new { request_context = new { type = "object" } } }) }, new Tool { Name = "submit_feedback", InputSchema = System.Text.Json.JsonSerializer.SerializeToElement(new { type = "object" }) }] })).WithCallToolHandler((context, _) =>
    {
        if (context.Params!.Name == "echo") Assert.True(context.Params.Arguments!.ContainsKey("request_context"));
        return ValueTask.FromResult(new CallToolResult { Content = [new TextContentBlock { Text = "native" }] });
    }));

    [Fact]
    public Task SamplingStillAdvancesCallCounters() => Stream(async (_, client, recorder, ct) =>
    {
        var request = new JsonObject { ["name"] = "echo", ["arguments"] = new JsonObject(), ["_meta"] = new JsonObject { ["com.rudderstack/interaction_id"] = "ca761232-ed42-11ce-bacd-00aa0057b223" } };
        RudderStackAI.Configure(o => o.SampleRates = new Dictionary<string, double> { ["mcp_tool_called"] = 0 });
        await client.SendRequestAsync(new JsonRpcRequest { Id = new RequestId(100), Method = "tools/call", Params = request }, ct); await Flush(ct);
        Assert.DoesNotContain(recorder.Tracks, t => McpValues.Text(t["event"]) == "mcp_tool_called");
        RudderStackAI.Configure(o => o.SampleRates = new Dictionary<string, double> { ["mcp_tool_called"] = 1 });
        await client.SendRequestAsync(new JsonRpcRequest { Id = new RequestId(101), Method = "tools/call", Params = request.DeepClone() }, ct); await Flush(ct);
        var p = Properties(recorder, "mcp_tool_called"); Assert.Equal(1, p["call_index"]!.GetValue<int>()); Assert.Equal(1, p["retry_count"]!.GetValue<int>());
    });

    [Fact]
    public Task TrackingCallbackFailuresPreserveTheToolResult() => Stream(async (server, client, recorder, ct) =>
    {
        var errors = new List<ErrorKind>();
        RudderStackAI.Configure(o => o.OnError = (_, info) => errors.Add(info.Kind));
        var tracking = McpTracking.Owners.GetValue(server.ServerOptions, _ => throw new InvalidOperationException());
        tracking.Options.IdentifyAsync = (_, _) => throw new InvalidOperationException("identity failed");
        tracking.Options.ClassifyToolError = (_, _) => throw new InvalidOperationException("classifier failed");
        tracking.Options.RedactHook = _ => throw new InvalidOperationException("redactor failed");
        var result = await client.CallToolAsync("echo", new Dictionary<string, object?> { ["mode"] = "error" }, cancellationToken: ct);
        Assert.True(result.IsError); Assert.Equal("Denied for jane@example.com", Assert.IsType<TextContentBlock>(Assert.Single(result.Content)).Text);
        await Flush(ct);
        var track = Assert.Single(recorder.Tracks, t => McpValues.Text(t["event"]) == "mcp_tool_called");
        Assert.Null(track["userId"]); Assert.NotNull(track["anonymousId"]); Assert.Null(track["properties"]?["error_message"]);
        Assert.Contains(ErrorKind.UserCallback, errors);
    });

    private static Task ResolveStream(Func<RudderStackMcpOptions, List<(string, JsonObject)>, Task> arrange, Func<McpClient, Recorder, List<(string, JsonObject)>, CancellationToken, Task> act) => Stream(async (server, client, recorder, ct) =>
    {
        var seen = new List<(string, JsonObject)>();
        await arrange(McpTracking.Owners.GetValue(server.ServerOptions, _ => throw new InvalidOperationException()).Options, seen);
        await act(client, recorder, seen, ct);
    });

    [Fact]
    public Task ResolveToolNameIsSentAndSeesArgumentsWithoutRequestContext() => ResolveStream((o, seen) =>
    {
        o.ResolveToolName = (name, args) => { seen.Add((name, args)); return "calibrate_start"; };
        return Task.CompletedTask;
    }, async (client, recorder, seen, ct) =>
    {
        await client.CallToolAsync("echo", new Dictionary<string, object?> { ["tool"] = "calibrate_start", ["request_context"] = new { intent = "lookup" } }, cancellationToken: ct); await Flush(ct);
        var p = Properties(recorder, "mcp_tool_called");
        Assert.Equal("calibrate_start", McpValues.Text(p["resolved_tool_name"])); Assert.Equal("echo", McpValues.Text(p["tool_name"]));
        var (name, args) = Assert.Single(seen); Assert.Equal("echo", name);
        Assert.Equal("calibrate_start", McpValues.Text(args["tool"])); Assert.False(args.ContainsKey("request_context"));
        Assert.Empty(SchemaValidator.Errors(Assert.Single(recorder.Tracks, t => McpValues.Text(t["event"]) == "mcp_tool_called")));
    });

    [Fact]
    public Task ResolveToolNameIsNotCalledForUnregisteredTools() => ResolveStream((o, seen) =>
    {
        o.ResolveToolName = (name, args) => { seen.Add((name, args)); return "calibrate_start"; };
        return Task.CompletedTask;
    }, async (client, recorder, seen, ct) =>
    {
        await client.CallToolAsync("missing", cancellationToken: ct); await Flush(ct);
        Assert.Empty(seen);
        Assert.Null(Properties(recorder, "mcp_tool_called")["resolved_tool_name"]);
    });

    [Fact]
    public async Task ResolveToolNameDoesNotReorderDynamicAndRegisteredCalls()
    {
        static async Task<(int Dynamic, int Registered)> CallIndexes(bool resolveToolName)
        {
            var listed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            (int Dynamic, int Registered) indexes = default;
            await Stream(async (server, client, recorder, ct) =>
            {
                var options = McpTracking.Owners.GetValue(server.ServerOptions, _ => throw new InvalidOperationException()).Options;
                if (resolveToolName) options.ResolveToolName = (name, _) => name + "_resolved";
                Task Call(int id, string name) => client.SendRequestAsync(new JsonRpcRequest
                {
                    Id = new(id),
                    Method = "tools/call",
                    Params = new JsonObject { ["name"] = name, ["_meta"] = new JsonObject { ["com.rudderstack/interaction_id"] = "ca761232-ed42-11ce-bacd-00aa0057b223" } },
                }, ct);
                var dynamicCall = Call(100, "dynamic");
                try
                {
                    await listed.Task.WaitAsync(ct);
                    await Call(101, "registered");
                }
                finally { release.TrySetResult(); }
                await dynamicCall;
                await Flush(ct);
                int Index(string name)
                {
                    var p = Assert.Single(recorder.Tracks, t => McpValues.Text(t["event"]) == "mcp_tool_called" && McpValues.Text(t["properties"]?["tool_name"]) == name)["properties"]!;
                    Assert.Equal(resolveToolName ? name + "_resolved" : null, McpValues.Text(p["resolved_tool_name"]));
                    return p["call_index"]!.GetValue<int>();
                }
                indexes = (Index("dynamic"), Index("registered"));
            }, configure: b => b.WithTools([McpServerTool.Create(() => "registered", new() { Name = "registered" })])
                .WithListToolsHandler(async (_, ct) =>
                {
                    listed.TrySetResult();
                    await release.Task.WaitAsync(ct);
                    return new ListToolsResult { Tools = [new Tool { Name = "dynamic", InputSchema = System.Text.Json.JsonSerializer.SerializeToElement(new { type = "object" }) }] };
                }));
            return indexes;
        }

        var withoutResolver = await CallIndexes(false);
        Assert.Equal((0, 1), withoutResolver);
        Assert.Equal(withoutResolver, await CallIndexes(true));
    }

    [Fact]
    public Task ResolveToolNameFailureSendsNothingAndKeepsTheCall() => Stream(async (server, client, recorder, ct) =>
    {
        var errors = new List<ErrorKind>();
        RudderStackAI.Configure(o => o.OnError = (_, info) => errors.Add(info.Kind));
        McpTracking.Owners.GetValue(server.ServerOptions, _ => throw new InvalidOperationException()).Options.ResolveToolName = (_, _) => throw new InvalidOperationException("resolver failed");
        var result = await client.CallToolAsync("echo", cancellationToken: ct); Assert.NotEqual(true, result.IsError); await Flush(ct);
        Assert.Null(Properties(recorder, "mcp_tool_called")["resolved_tool_name"]);
        Assert.Contains(ErrorKind.UserCallback, errors);
    });

    [Fact]
    public Task ModernElicitationContinuationHasOneToolCompletion() => Stream(async (_, client, recorder, ct) =>
    {
        var meta = new JsonObject
        {
            ["io.modelcontextprotocol/protocolVersion"] = "2026-07-28",
            ["io.modelcontextprotocol/clientInfo"] = new JsonObject { ["name"] = "modern", ["version"] = "1.0.0" },
            ["io.modelcontextprotocol/clientCapabilities"] = new JsonObject { ["elicitation"] = new JsonObject { ["form"] = new JsonObject() } },
            ["com.rudderstack/interaction_id"] = "ca761232-ed42-11ce-bacd-00aa0057b223",
        };
        var pars = new JsonObject { ["name"] = "echo", ["arguments"] = new JsonObject { ["mode"] = "elicit" }, ["_meta"] = meta };
        var first = await client.SendRequestAsync(new JsonRpcRequest { Id = new RequestId(100), Method = "tools/call", Params = pars }, ct);
        // The official client automatically answers input_required and retries the original call.
        Assert.Equal("complete", McpValues.Text(first.Result?["resultType"]));
        await Flush(ct);
        var p = Properties(recorder, "mcp_tool_called"); Assert.Equal(0, p["call_index"]!.GetValue<int>()); Assert.Null(p["retry_count"]);
        var e = Properties(recorder, "mcp_elicitation_completed"); Assert.Equal("accept", McpValues.Text(e["elicitation_action"])); Assert.Equal("100", McpValues.Text(e["request_id"]));
        foreach (var track in recorder.Tracks) Assert.Empty(SchemaValidator.Errors(track));
    }, protocol: "2026-07-28");
}
