extern alias Rudder;

using System.Diagnostics;
using System.IO.Pipelines;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using ModelContextProtocol;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using Xunit;

namespace RudderStack.AI.ModelContextProtocol.Tests;

public sealed class ReviewRegressionTests
{
    [Fact]
    public Task FreshListingRestoresSdkFeedbackAfterNativeRemoval()
    {
        var native = true;
        return BoundaryTests.Stream(async (_, client, _, ct) =>
        {
            var first = Assert.Single(await client.ListToolsAsync(cancellationToken: ct), t => t.Name == "submit_feedback");
            Assert.Equal("Native feedback", first.Description);
            native = false;
            var restored = Assert.Single(await client.ListToolsAsync(cancellationToken: ct), t => t.Name == "submit_feedback");
            Assert.StartsWith("Send feedback about this server", restored.Description);
        }, configure: b => b.WithListToolsHandler((_, _) => ValueTask.FromResult(new ListToolsResult
        {
            Tools = native ? [new Tool { Name = "submit_feedback", Description = "Native feedback", InputSchema = JsonSerializer.SerializeToElement(new { type = "object" }) }] : [],
        })));
    }

    [Fact]
    public Task InternalScanReplacesCatalogWithoutDiscardingResolvedMetadata()
    {
        var native = true;
        return BoundaryTests.Stream(async (server, client, recorder, ct) =>
        {
            await client.ListToolsAsync(cancellationToken: ct);
            var tracking = McpTracking.Owners.GetValue(server.ServerOptions, _ => throw new InvalidOperationException());
            var identity = new TaskCompletionSource<McpIdentity?>(TaskCreationOptions.RunContinuationsAsynchronously);
            tracking.Options.IdentifyAsync = (_, _) => new(identity.Task);
            try
            {
                await client.CallToolAsync("echo", new Dictionary<string, object?> { ["text"] = "private" }, cancellationToken: ct);
                var catalog = tracking.Standalone(server).State.Catalog;
                native = false;
                catalog.ToolsLearnedAt = null;
                await client.CallToolAsync("other", cancellationToken: ct);
                for (var i = 0; i < 100 && catalog.Tools.Count > 0; i++) await Task.Delay(10, ct);
                Assert.Empty(catalog.Tools);
            }
            finally { identity.TrySetResult(new() { UserId = "test-user" }); }
            Assert.True(await RudderStackAI.FlushAsync(ct: ct));
            var p = Assert.Single(recorder.Tracks, t => McpValues.Text(t["event"]) == "mcp_tool_called" && McpValues.Text(t["properties"]?["tool_name"]) == "echo")["properties"]!;
            Assert.Equal("text", McpValues.Text(Assert.Single(p["argument_keys"]!.AsArray())));
            Assert.Single(recorder.Tracks, t => McpValues.Text(t["event"]) == "record_created");
        }, configure: b => b.WithListToolsHandler((_, _) => ValueTask.FromResult(new ListToolsResult
        {
            Tools = native ? [new Tool { Name = "echo", InputSchema = JsonSerializer.SerializeToElement(new { type = "object", properties = new { text = new { type = "string" } } }) }] : [],
        })));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AlternateCallToolHandlerStartsAndEmitsToolCalled(bool configureAfterTracking)
    {
        var recorder = ServerTests.Recorder();
        var toServer = new Pipe(); var toClient = new Pipe();
        var services = new ServiceCollection(); services.AddLogging();
        var builder = services.AddMcpServer().WithStreamServerTransport(toServer.Reader.AsStream(), toClient.Writer.AsStream());
        builder.WithListToolsHandler((_, _) => ValueTask.FromResult(new ListToolsResult
        {
            Tools = [new Tool { Name = "echo", InputSchema = JsonSerializer.SerializeToElement(new { type = "object" }) }],
        }));
        void ConfigureAlternate() => services.Configure<McpServerOptions>(o =>
        {
#pragma warning disable MCPEXP002 // Exercise the SDK's explicit alternate call-tool handler.
            o.Handlers.CallToolWithAlternateHandler = (context, _) =>
            {
                Assert.Equal("echo", context.Params.Name);
                return ValueTask.FromResult(new ResultOrAlternate<CallToolResult>(new() { Content = [new TextContentBlock { Text = "alternate handler" }] }));
            };
#pragma warning restore MCPEXP002
        });
        // Both registration orders must see the final handler configuration.
        if (!configureAfterTracking) ConfigureAlternate();
        builder.WithRudderStack(o => { o.Analytics = recorder; o.IdentifyAsync = (_, _) => ValueTask.FromResult<McpIdentity?>(new() { UserId = "test-user" }); });
        if (configureAfterTracking) ConfigureAlternate();
        await using var provider = services.BuildServiceProvider();
        var server = provider.GetRequiredService<McpServer>();
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        stop.CancelAfter(TimeSpan.FromSeconds(15));
        var running = server.RunAsync(stop.Token);
        await using var client = await McpClient.CreateAsync(new StreamClientTransport(toServer.Writer.AsStream(), toClient.Reader.AsStream()), ServerTests.ClientOptions(), cancellationToken: stop.Token);
        try
        {
            await client.ListToolsAsync(cancellationToken: stop.Token);
            var result = await client.CallToolAsync("echo", cancellationToken: stop.Token);
            Assert.Equal("alternate handler", Assert.IsType<TextContentBlock>(Assert.Single(result.Content)).Text);
            Assert.True(await RudderStackAI.FlushAsync(ct: stop.Token));
            var track = Assert.Single(recorder.Tracks, t => McpValues.Text(t["event"]) == "mcp_tool_called");
            Assert.Equal("echo", McpValues.Text(track["properties"]?["tool_name"]));
            Assert.Equal("success", McpValues.Text(track["properties"]?["tool_status"]));
        }
        finally { await stop.CancelAsync(); await running; }
    }

    [Theory]
    [InlineData("submit_feedback")]
    [InlineData("request_capability")]
    public Task InjectionChecksAllNativeToolPages(string nativeName) => BoundaryTests.Stream(async (server, client, _, ct) =>
    {
        var tracking = McpTracking.Owners.GetValue(server.ServerOptions, _ => throw new InvalidOperationException());
        if (nativeName == "request_capability")
        {
            tracking.Options.FeedbackRequests = null;
#pragma warning disable CS0618
            tracking.Options.CapabilityRequests = new();
#pragma warning restore CS0618
        }
        var tools = await client.ListToolsAsync(cancellationToken: ct);
        Assert.Single(tools, t => t.Name == nativeName);
    }, configure: b => b.WithListToolsHandler((context, _) => ValueTask.FromResult(new ListToolsResult
    {
        Tools = [new Tool { Name = context.Params?.Cursor is null ? nativeName : "echo", InputSchema = JsonSerializer.SerializeToElement(new { type = "object" }) }],
        NextCursor = context.Params?.Cursor is null ? "last" : null,
    })));
    [Theory]
    [InlineData("success")]
    [InlineData("error")]
    [InlineData("slow_serializer")]
    public Task HandlerDurationExcludesSerializationAndWrite(string outcome)
    {
        var clock = new FakeTimeProvider(DateTimeOffset.FromUnixTimeMilliseconds(10000));
        var calls = 0;
        return BoundaryTests.Stream(async (server, client, recorder, ct) =>
        {
            var tracking = McpTracking.Owners.GetValue(server.ServerOptions, _ => throw new InvalidOperationException());
            tracking.Options.EventRules = new Dictionary<string, ToolEventRule> { ["echo"] = new("looked_up") };
            Task Call(int id) => client.SendRequestAsync(new JsonRpcRequest { Id = new(id), Method = "tools/call", Params = new JsonObject { ["name"] = "echo", ["arguments"] = new JsonObject(), ["_meta"] = new JsonObject { ["com.rudderstack/interaction_id"] = "12345678-1234-1234-1234-123456789abc" } } }, ct);
            RudderStackAI.Clock = clock;
            try
            {
                if (outcome == "error") await Assert.ThrowsAsync<McpProtocolException>(async () => await Call(100));
                else await Call(100);
                await Task.Delay(100, ct);
                clock.Advance(TimeSpan.FromMilliseconds(100));
                await Call(101);
                Assert.True(await RudderStackAI.FlushAsync(ct: ct));
                var events = recorder.Tracks.Where(t => McpValues.Text(t["event"]) == "mcp_tool_called").ToArray();
                Assert.Equal(2, events.Length);
                // Allow CI and coverage slowdowns; the 500 ms write and 800 ms serializer must stay outside.
                Assert.InRange(events[0]["properties"]!["duration_ms"]!.GetValue<double>(), 10, 400);
                Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(10010), DateTimeOffset.Parse(events[0]["timestamp"]!.GetValue<string>(), System.Globalization.CultureInfo.InvariantCulture));
                var declared = recorder.Tracks.Where(t => McpValues.Text(t["event"]) == "looked_up").ToArray();
                Assert.Equal(2, declared.Length);
                Assert.Equal(events[0]["timestamp"]!.GetValue<string>(), declared[0]["timestamp"]!.GetValue<string>());
                var expectedGap = outcome == "slow_serializer" ? 1400 : 600;
                // Task.Delay can wake early relative to Stopwatch; a post-write end would leave only about 100 ms.
                Assert.InRange(events[1]["properties"]!["ms_since_previous_call"]!.GetValue<double>(), expectedGap - 50, expectedGap + 150);
            }
            finally { RudderStackAI.Clock = TimeProvider.System; }
        }, configure: b =>
        {
            b.WithCallToolHandler((_, _) =>
            {
                Thread.Sleep(10);
                clock.Advance(TimeSpan.FromMilliseconds(10));
                var first = Interlocked.Increment(ref calls) == 1;
                if (first && outcome == "error") throw new McpProtocolException("Synthetic failure", McpErrorCode.InvalidParams);
                return ValueTask.FromResult(new CallToolResult { Content = [new TextContentBlock { Text = "ready" }] });
            });
            // Model serialization work between the typed handler return and the outgoing tracking filter.
            b.Services.Configure<McpServerOptions>(o => o.Filters.Message.OutgoingFilters.Insert(0, next => async (context, ct) =>
            {
                if (outcome == "slow_serializer" && McpTracking.Wire(context.JsonRpcMessage)["id"]?.ToJsonString() == "100")
                {
                    await Task.Delay(800, ct);
                    clock.Advance(TimeSpan.FromMilliseconds(800));
                }
                await next(context, ct);
            }));
            b.Services.Configure<McpServerOptions>(o => o.Filters.Message.OutgoingFilters.Add(next => async (context, ct) =>
            {
                if (McpTracking.Wire(context.JsonRpcMessage)["id"]?.ToJsonString() == "100")
                {
                    await Task.Delay(500, ct);
                    clock.Advance(TimeSpan.FromMilliseconds(500));
                }
                await next(context, ct);
            }));
        });
    }
    [Theory]
    [InlineData("tools/call", false)]
    [InlineData("tools/call", true)]
    [InlineData("resources/read", false)]
    [InlineData("resources/read", true)]
    [InlineData("prompts/get", false)]
    [InlineData("prompts/get", true)]
    public Task TrackedHandlerFreezesCompletionOnReturnOrThrow(string method, bool throws) => BoundaryTests.Stream(async (server, _, _, ct) =>
    {
        var tracking = McpTracking.Owners.GetValue(server.ServerOptions, _ => throw new InvalidOperationException());
        var request = tracking.Standalone(server);
        request.Message.Method = method;
        using var scope = McpTracking.Enter(request);
        var filters = server.ServerOptions.Filters.Request;
        Task invoke = method switch
        {
            "tools/call" => filters.CallToolFilters[0]((_, _) => throws ? throw new InvalidOperationException() : ValueTask.FromResult(new CallToolResult()))(new(server, request.Message, new() { Name = "echo" }), ct).AsTask(),
            "resources/read" => filters.ReadResourceFilters[0]((_, _) => throws ? throw new InvalidOperationException() : ValueTask.FromResult(new ReadResourceResult()))(new(server, request.Message, new() { Uri = "gateway://status" }), ct).AsTask(),
            _ => filters.GetPromptFilters[0]((_, _) => throws ? throw new InvalidOperationException() : ValueTask.FromResult(new GetPromptResult()))(new(server, request.Message, new() { Name = "summary" }), ct).AsTask(),
        };
        if (throws) await Assert.ThrowsAsync<InvalidOperationException>(async () => await invoke);
        else await invoke;
        Assert.NotNull(request.End);
        Assert.NotNull(request.CompletedAt);
        var end = request.End;
        var completedAt = request.CompletedAt;
        McpTracking.HandlerFinished(request);
        Assert.Equal(end, request.End);
        Assert.Equal(completedAt, request.CompletedAt);
    });

    [Theory]
    [InlineData("gateway://items/123", "gateway://items/{id}")]
    [InlineData("gateway://items/", "unknown")]
    public Task ResourceTemplateMatchesOnlyNonemptyParameters(string uri, string expected) => BoundaryTests.Stream(async (_, client, recorder, ct) =>
    {
        await client.ListResourceTemplatesAsync(cancellationToken: ct);
        await client.ReadResourceAsync(uri, cancellationToken: ct);
        Assert.True(await RudderStackAI.FlushAsync(ct: ct));
        var p = Assert.Single(recorder.Tracks, t => McpValues.Text(t["event"]) == "mcp_resource_read")["properties"]!;
        Assert.Equal(expected, McpValues.Text(p["resource_name"]));
    }, configure: b => b.WithListResourceTemplatesHandler((_, _) => ValueTask.FromResult(new ListResourceTemplatesResult
    {
        ResourceTemplates = [new ResourceTemplate { Name = "items", UriTemplate = "gateway://items/{id}" }],
    })));

    [Fact]
    public Task ElicitationDurationExcludesIdentityWait() => BoundaryTests.Stream(async (server, _, recorder, ct) =>
    {
        var tracking = McpTracking.Owners.GetValue(server.ServerOptions, _ => throw new InvalidOperationException());
        var request = tracking.Standalone(server);
        var identity = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var clock = new FakeTimeProvider(DateTimeOffset.FromUnixTimeMilliseconds(10000));
        request.Ready = identity.Task;
        request.Start = Stopwatch.GetTimestamp() - (Stopwatch.Frequency / 100);
        RudderStackAI.Clock = clock;
        try
        {
            McpTracking.FinishElicitation(request, new JsonObject { ["result"] = new JsonObject { ["action"] = "accept" } });
            await Task.Delay(500, ct);
            clock.Advance(TimeSpan.FromSeconds(5));
            identity.TrySetResult();
            Assert.True(await RudderStackAI.FlushAsync(ct: ct));
            var elicitation = Assert.Single(recorder.Tracks, t => McpValues.Text(t["event"]) == "mcp_elicitation_completed");
            // Allow CI and coverage slowdowns; the 500 ms identity wait must stay outside.
            Assert.InRange(elicitation["properties"]!["duration_ms"]!.GetValue<double>(), 10, 400);
            Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(15000), DateTimeOffset.Parse(elicitation["timestamp"]!.GetValue<string>(), System.Globalization.CultureInfo.InvariantCulture));
        }
        finally { identity.TrySetResult(); RudderStackAI.Clock = TimeProvider.System; }
    });
}
