extern alias Rudder;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using Xunit;
namespace RudderStack.AI.ModelContextProtocol.Tests;

public sealed class Round2RegressionTests
{
    [Fact]
    public Task DeferredIdentityLocalRejectionKeepsIdentity() => BoundaryTests.Stream(async (server, client, recorder, ct) =>
    {
        var tracker = McpTracking.Owners.GetValue(server.ServerOptions, _ => throw new InvalidOperationException());
        var identity = new TaskCompletionSource<McpIdentity?>(TaskCreationOptions.RunContinuationsAsynchronously);
        tracker.Options.IdentifyAsync = (_, _) => new(identity.Task);
        try { await client.CallToolAsync("echo", new Dictionary<string, object?> { ["mode"] = "elicit" }, cancellationToken: ct).AsTask().WaitAsync(TimeSpan.FromSeconds(2), ct); }
        finally { identity.TrySetResult(new() { UserId = "deferred-user", AccountId = "deferred-account" }); }
        Assert.True(await RudderStackAI.FlushAsync(ct: ct));
        Assert.Single(recorder.Tracks, t => McpValues.Text(t["event"]) == "mcp_tool_called");
        var elicit = Assert.Single(recorder.Tracks, t => McpValues.Text(t["event"]) == "mcp_elicitation_completed");
        Assert.Equal("deferred-user", McpValues.Text(elicit["userId"]));
        Assert.Equal("deferred-account", McpValues.Text(elicit["properties"]?["account_id"]));
    }, elicit: false);

    [Fact]
    public Task ShutdownDoesNotAdmitNewIdentityWaits() => BoundaryTests.Stream(async (server, client, recorder, ct) =>
    {
        Assert.True(await RudderStackAI.ShutdownAsync(TimeSpan.FromSeconds(1), ct));
        var tracker = McpTracking.Owners.GetValue(server.ServerOptions, _ => throw new InvalidOperationException());
        var identity = new TaskCompletionSource<McpIdentity?>(TaskCreationOptions.RunContinuationsAsynchronously);
        tracker.Options.IdentifyAsync = (_, _) => new(identity.Task);
        bool flushed;
        try
        {
            await client.CallToolAsync("echo", cancellationToken: ct).AsTask().WaitAsync(TimeSpan.FromSeconds(2), ct);
            flushed = await RudderStackAI.FlushAsync(TimeSpan.FromMilliseconds(100), ct);
        }
        finally { identity.TrySetResult(new() { UserId = "late" }); }
        await RudderStackAI.FlushAsync(ct: ct);
        Assert.True(flushed);
    });

    [Fact]
    public Task LateNativeFeedbackToolIsNotIntercepted()
    {
        var registered = false;
        var nativeCalls = 0;
        var schema = JsonSerializer.SerializeToElement(new { type = "object" });
        return BoundaryTests.Stream(async (_, client, recorder, ct) =>
        {
            await client.ListToolsAsync(cancellationToken: ct);
            registered = true;
            var result = await client.CallToolAsync("submit_feedback", new Dictionary<string, object?> { ["category"] = "positive_feedback", ["feedback"] = "Works" }, cancellationToken: ct);
            await RudderStackAI.FlushAsync(ct: ct);
            Assert.Equal(1, nativeCalls);
            Assert.Equal("native feedback", Assert.IsType<TextContentBlock>(Assert.Single(result.Content)).Text);
        }, configure: b => b.WithListToolsHandler((_, _) => ValueTask.FromResult(new ListToolsResult { Tools = registered ? [new Tool { Name = "submit_feedback", InputSchema = schema }] : [] }))
            .WithCallToolHandler((_, _) => { Interlocked.Increment(ref nativeCalls); return ValueTask.FromResult(new CallToolResult { Content = [new TextContentBlock { Text = "native feedback" }] }); }));
    }

    [Fact]
    public async Task StatelessUnknownCallsDoNotPageCatalogEveryRequest()
    {
        var lists = 0;
        var recorder = ServerTests.Recorder();
        var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions { ContentRootPath = AppContext.BaseDirectory }); builder.Logging.ClearProviders();
        ServerTests.Configure(builder.Services.AddMcpServer().WithHttpTransport(o => o.Stateless = true), recorder)
            .WithListToolsHandler((_, _) => { Interlocked.Increment(ref lists); return ValueTask.FromResult(new ListToolsResult { Tools = [] }); });
        await using var app = builder.Build(); app.MapMcp("/mcp"); app.Urls.Add("http://127.0.0.1:0");
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await app.StartAsync(stop.Token);
        await using var client = await McpClient.CreateAsync(new HttpClientTransport(new() { Endpoint = new Uri(app.Urls.Single() + "/mcp") }), ServerTests.ClientOptions(), cancellationToken: stop.Token);
        await client.ListToolsAsync(cancellationToken: stop.Token);
        var before = lists;
        for (var i = 0; i < 3; i++) await client.CallToolAsync("unregistered-" + i, cancellationToken: stop.Token);
        await RudderStackAI.FlushAsync(ct: stop.Token);
        await client.DisposeAsync(); await app.StopAsync(stop.Token);
        Assert.Equal(before, lists);
    }

    [Fact]
    public async Task SessionEndCannotRepopulateDeferredState()
    {
        var identity = new TaskCompletionSource<McpIdentity?>(TaskCreationOptions.RunContinuationsAsynchronously);
        McpTracking.ServerState? state = null;
        var recorder = ServerTests.Recorder();
        var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions { ContentRootPath = AppContext.BaseDirectory }); builder.Logging.ClearProviders();
        ServerTests.Configure(builder.Services.AddMcpServer().WithHttpTransport(o => o.Stateless = false), recorder,
            o => o.IdentifyAsync = (context, _) => context.ToolName is null ? ValueTask.FromResult<McpIdentity?>(new() { UserId = "session-user" }) : new(identity.Task))
            .WithCallToolHandler((context, _) =>
            {
                var tracker = McpTracking.Owners.GetValue(context.Server.ServerOptions, _ => throw new InvalidOperationException());
                state = tracker.Standalone(context.Server).State;
                return ValueTask.FromResult(new CallToolResult { Content = [] });
            });
        await using var app = builder.Build(); app.MapMcp("/mcp"); app.Urls.Add("http://127.0.0.1:0");
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await app.StartAsync(stop.Token);
        var client = await McpClient.CreateAsync(new HttpClientTransport(new() { Endpoint = new Uri(app.Urls.Single() + "/mcp") }), ServerTests.ClientOptions(), cancellationToken: stop.Token);
        try
        {
            await client.CallToolAsync("echo", cancellationToken: stop.Token);
            await client.DisposeAsync();
            Assert.NotNull(state);
            Assert.Null(state.Client);
        }
        finally { identity.TrySetResult(new() { UserId = "session-user" }); }
        Assert.True(await RudderStackAI.FlushAsync(ct: stop.Token));
        await app.StopAsync(stop.Token);
        Assert.Empty(state.Counters);
    }
}
