extern alias Rudder;

using System.Security.Claims;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using Xunit;

namespace RudderStack.AI.ModelContextProtocol.Tests;

public sealed class SessionIsolationTests
{
    private sealed class SessionTransport(string id) : ITransport
    {
        public string SessionId => id;
        public ChannelReader<JsonRpcMessage> MessageReader => Channel.CreateUnbounded<JsonRpcMessage>().Reader;
        public Task SendMessageAsync(JsonRpcMessage message, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    [Fact]
    public async Task BackgroundSessionsWithSharedOptionsStayIsolated()
    {
        var tracking = new McpTracking(new()); var options = new McpServerOptions();
        await using var a = McpServer.Create(new SessionTransport("session-A"), options);
        await using var b = McpServer.Create(new SessionTransport("session-B"), options);
        Assert.NotSame(tracking.Standalone(a).State, tracking.Standalone(b).State);
    }

    [Theory]
    [InlineData("response")]
    [InlineData("cancel")]
    [InlineData("elicitation")]
    [InlineData("anonymous")]
    public async Task StatefulSessionsIsolateIdsClientsAndProtocol(string scenario)
    {
        var recorder = ServerTests.Recorder();
        var startedA = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var startedB = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseA = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseB = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var elicitedA = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var elicitedB = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var elicitationIds = new List<string>();
        McpTracking.ServerState? stateA = null, stateB = null;
        var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions { ContentRootPath = AppContext.BaseDirectory }); builder.Logging.ClearProviders();
        ServerTests.Configure(builder.Services.AddMcpServer(o => o.ServerInfo = new() { Name = "sessions", Version = "1.0.0" }).WithHttpTransport(o => o.Stateless = false), recorder, o =>
        {
            o.IdentifyAsync = scenario == "anonymous" ? null : (context, _) =>
            {
                var user = context.User?.FindFirst("call-user")?.Value;
                return ValueTask.FromResult<McpIdentity?>(new() { UserId = user, AccountId = user + "-account" });
            };
        }).WithCallToolHandler(async (context, ct) =>
        {
            var a = context.Params.Arguments!["text"].GetString() == "A";
            if (a) stateA = McpTracking.Current!.State; else stateB = McpTracking.Current!.State;
            (a ? startedA : startedB).TrySetResult();
            if (scenario == "elicitation") await context.Server.ElicitWithRudderStackAsync(new() { Message = "Confirm?", RequestedSchema = new() }, ct);
            else await (a ? releaseA : releaseB).Task.WaitAsync(ct);
            return new CallToolResult { IsError = a && scenario == "response", Content = [new TextContentBlock { Text = a ? "A result" : "B result" }] };
        });
        builder.Services.Configure<McpServerOptions>(o => o.Filters.Message.OutgoingFilters.Add(next => (context, ct) =>
        {
            if (context.JsonRpcMessage is JsonRpcRequest { Method: "elicitation/create" } request)
                lock (elicitationIds) elicitationIds.Add(McpTracking.Id(request.Id));
            return next(context, ct);
        }));
        await using var app = builder.Build();
        app.Use((context, next) =>
        {
            context.User = new ClaimsPrincipal(new ClaimsIdentity([new Claim("call-user", context.Request.Headers["X-User"].ToString()), new Claim("sub", context.Request.Headers["X-User"].ToString())], "test"));
            return next(context);
        });
        app.MapMcp("/mcp"); app.Urls.Add("http://127.0.0.1:0");
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await app.StartAsync(stop.Token);
        using var httpA = new HttpClient(); httpA.DefaultRequestHeaders.Add("X-User", "A");
        using var httpB = new HttpClient(); httpB.DefaultRequestHeaders.Add("X-User", "B");
        var endpoint = new Uri(app.Urls.Single() + "/mcp");
        var optionsA = ServerTests.ClientOptions(); optionsA.ClientInfo!.Name = "client-A"; optionsA.ProtocolVersion = "2024-11-05";
        var optionsB = ServerTests.ClientOptions(); optionsB.ClientInfo!.Name = "client-B";
        if (scenario == "elicitation")
        {
            optionsA.ProtocolVersion = "2025-11-25";
            optionsA.Handlers.ElicitationHandler = async (_, ct) => { elicitedA.TrySetResult(); await releaseA.Task.WaitAsync(ct); return new() { Action = "accept" }; };
            optionsB.Handlers.ElicitationHandler = async (_, ct) => { elicitedB.TrySetResult(); await releaseB.Task.WaitAsync(ct); return new() { Action = "decline" }; };
        }
        await using var clientA = await McpClient.CreateAsync(new HttpClientTransport(new() { Endpoint = endpoint }, httpA), optionsA, cancellationToken: stop.Token);
        await using var clientB = await McpClient.CreateAsync(new HttpClientTransport(new() { Endpoint = endpoint }, httpB), optionsB, cancellationToken: stop.Token);
        using var cancelB = CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
        static JsonRpcRequest Call(string user) => new() { Id = new(100), Method = "tools/call", Params = new JsonObject { ["name"] = "echo", ["arguments"] = new JsonObject { ["text"] = user } } };
        var reqA = clientA.SendRequestAsync(Call("A"), stop.Token); await startedA.Task.WaitAsync(stop.Token);
        var reqB = clientB.SendRequestAsync(Call("B"), cancelB.Token); await startedB.Task.WaitAsync(stop.Token);
        if (scenario == "elicitation")
        {
            await Task.WhenAll(elicitedA.Task, elicitedB.Task).WaitAsync(stop.Token);
            Assert.Equal(2, elicitationIds.Count); Assert.Equal(elicitationIds[0], elicitationIds[1]);
        }
        if (scenario == "cancel")
        {
            await clientB.SendMessageAsync(new JsonRpcNotification { Method = "notifications/cancelled", Params = new JsonObject { ["requestId"] = 100 } }, stop.Token);
            await cancelB.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await reqB);
        }
        releaseA.TrySetResult(); await reqA;
        releaseB.TrySetResult(); if (scenario != "cancel") await reqB;
        await clientA.DisposeAsync(); await clientB.DisposeAsync();
        Assert.True(await RudderStackAI.FlushAsync(ct: stop.Token));
        var events = recorder.Tracks.Where(t => McpValues.Text(t["event"]) == "mcp_tool_called").ToArray();
        Assert.Equal(2, events.Length);
        foreach (var user in new[] { "A", "B" })
        {
            var track = Assert.Single(events, t => McpValues.Text(t["properties"]?["client_name"]) == "client-" + user);
            var p = track["properties"]!;
            Assert.Equal(user == "A" ? optionsA.ProtocolVersion : optionsB.ProtocolVersion, McpValues.Text(p["protocol_version"]));
            Assert.Equal((scenario == "cancel" && user == "B") || (scenario == "response" && user == "A") ? "error" : "success", McpValues.Text(p["tool_status"]));
            if (scenario != "anonymous") { Assert.Equal(user, McpValues.Text(track["userId"])); Assert.Equal(user + "-account", McpValues.Text(p["account_id"])); }
        }
        if (scenario == "elicitation")
        {
            foreach (var user in new[] { "A", "B" })
                Assert.Contains(recorder.Tracks, t => McpValues.Text(t["event"]) == "mcp_elicitation_completed" && McpValues.Text(t["userId"]) == user && McpValues.Text(t["properties"]?["elicitation_action"]) == (user == "A" ? "accept" : "decline"));
        }

        foreach (var state in new[] { stateA, stateB })
        {
            Assert.NotNull(state); Assert.Empty(state.Pending); Assert.Empty(state.Counters); Assert.Empty(state.Continuations);
            Assert.Null(state.Client); Assert.Null(state.Protocol);
        }
        await app.StopAsync(stop.Token);
    }
}
