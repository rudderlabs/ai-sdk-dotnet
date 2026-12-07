extern alias Rudder;

using System.IO.Pipelines;
using System.Security.Claims;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using ModelContextProtocol;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using RudderStack.AI.Testing;
using RudderStack.AI.TestKit;
using Xunit;

namespace RudderStack.AI.ModelContextProtocol.Tests;

public sealed class ServerTests
{
    private static readonly JsonElement Schema = JsonSerializer.SerializeToElement(new { type = "object", properties = new { mode = new { type = "string" }, text = new { type = "string" } } });
    internal static IMcpServerBuilder Configure(IMcpServerBuilder builder, Recorder recorder, Action<RudderStackMcpOptions>? extra = null)
    {
        builder.WithListToolsHandler((_, _) => ValueTask.FromResult(new ListToolsResult { Tools = [new Tool { Name = "echo", InputSchema = Schema }] }))
            .WithCallToolHandler(async (context, ct) =>
            {
                var args = context.Params.Arguments;
                Assert.False(args?.ContainsKey("request_context") == true);
                var mode = args is not null && args.TryGetValue("mode", out var modeValue) ? modeValue.GetString() : null;
                if (mode == "rpc") throw new McpProtocolException("Invalid params for jane@example.com", McpErrorCode.InvalidParams);
                if (mode == "exception") throw new McpException("Upstream failed for jane@example.com");
                if (mode == "wait") await Task.Delay(Timeout.Infinite, ct);
                if (mode == "elicit") await context.Server.ElicitWithRudderStackAsync(new ElicitRequestParams { Message = "Confirm?", RequestedSchema = new() }, ct);
                if (mode == "events")
                {
                    context.Server.TrackMcpEventSubscription(new() { Action = "created", SubscriptionId = "subscription", EventName = "record.created", UserId = "explicit", Arguments = new() { ["record"] = "never sent" } });
                    var sender = context.Server.WrapMcpEventSender((_, _) => Task.FromResult(new McpEventDeliveryOutcome { HttpStatus = 204, AttemptCount = 2 }));
                    await sender(new() { SubscriptionId = "subscription", EventId = "event", EventName = "record.created", UserId = "explicit", Payload = "secret payload" }, ct);
                }
                return new CallToolResult { IsError = mode == "error", Content = [new TextContentBlock { Text = mode == "error" ? "Denied for jane@example.com" : "{\"created\":true}" }], StructuredContent = JsonSerializer.SerializeToElement(new { created = true }) };
            })
            .WithListResourcesHandler((_, _) => ValueTask.FromResult(new ListResourcesResult { Resources = [new Resource { Name = "status", Uri = "gateway://status" }] }))
            .WithReadResourceHandler((_, _) => ValueTask.FromResult(new ReadResourceResult { Contents = [new TextResourceContents { Uri = "gateway://status", Text = "ready" }] }))
            .WithListPromptsHandler((_, _) => ValueTask.FromResult(new ListPromptsResult { Prompts = [new Prompt { Name = "summary" }] }))
            .WithGetPromptHandler((_, _) => ValueTask.FromResult(new GetPromptResult { Messages = [new PromptMessage { Role = Role.User, Content = new TextContentBlock { Text = "Summarize status" } }] }));
        return builder.WithRudderStack(o =>
        {
            o.Analytics = recorder;
            o.CaptureContent = true;
            o.RequestContext = new() { Enabled = true, Intents = ["lookup"] };
            o.FeedbackRequests = new();
            o.McpEvents = true;
            o.IdentifyAsync = (context, _) => ValueTask.FromResult<McpIdentity?>(new() { UserId = context.User?.FindFirst("call-user")?.Value ?? context.User?.FindFirst("sub")?.Value ?? "stdio-user", AccountId = "account" });
            o.EventRules = new Dictionary<string, ToolEventRule> { ["echo"] = new("record_created") { When = (_, result) => result is JsonObject { } obj && obj["created"]?.GetValue<bool>() == true, Properties = (_, _) => new Dictionary<string, object?> { ["created"] = true, ["toolName"] = "spoof" } } };
            extra?.Invoke(o);
        });
    }
    internal static McpClientOptions ClientOptions(bool elicitation = true) => new()
    {
        ProtocolVersion = "2025-11-25",
        ClientInfo = new() { Name = "test-client", Version = "1.2.3" },
        Handlers = new() { ElicitationHandler = elicitation ? (_, _) => ValueTask.FromResult(new ElicitResult { Action = "accept" }) : null },
    };
    internal static Recorder Recorder()
    {
        RudderStackAI.ResetForTests(); McpTracking.ResetForTests(); RudderStackAI.Configure(_ => { }); return new();
    }
    private static async Task Exercise(McpClient client, Recorder recorder, CancellationToken ct)
    {
        var tools = await client.ListToolsAsync(cancellationToken: ct);
        var echo = Assert.Single(tools, t => t.Name == "echo");
        Assert.True(echo.JsonSchema.GetProperty("properties").TryGetProperty("request_context", out _));
        Assert.Contains(tools, t => t.Name == "submit_feedback");
        await client.ListResourcesAsync(cancellationToken: ct); await client.ListPromptsAsync(cancellationToken: ct);
        await client.CallToolAsync("echo", new Dictionary<string, object?> { ["text"] = "never sent", ["request_context"] = new { intent = "lookup", user_sentiment = "positive", call_reason = "lookup for jane@example.com" } }, cancellationToken: ct);
        Assert.True((await client.CallToolAsync("echo", new Dictionary<string, object?> { ["mode"] = "error" }, cancellationToken: ct)).IsError);
        await Assert.ThrowsAsync<McpProtocolException>(async () => await client.CallToolAsync("echo", new Dictionary<string, object?> { ["mode"] = "rpc" }, cancellationToken: ct));
        Assert.True((await client.CallToolAsync("echo", new Dictionary<string, object?> { ["mode"] = "exception" }, cancellationToken: ct)).IsError);
        await client.ReadResourceAsync("gateway://status", cancellationToken: ct); await client.GetPromptAsync("summary", cancellationToken: ct);
        await client.CallToolAsync("submit_feedback", new Dictionary<string, object?> { ["category"] = "positive_feedback", ["feedback"] = "Works well" }, cancellationToken: ct);
        await client.CallToolAsync("echo", new Dictionary<string, object?> { ["mode"] = "elicit" }, cancellationToken: ct);
        await client.CallToolAsync("echo", new Dictionary<string, object?> { ["mode"] = "events" }, cancellationToken: ct);
        Assert.True(await RudderStackAI.ShutdownAsync(ct: ct));
        var toolEvents = recorder.Tracks.Where(t => t["event"]!.GetValue<string>() == "mcp_tool_called").OrderBy(t => int.Parse(McpValues.Text(t["properties"]?["request_id"])!, System.Globalization.CultureInfo.InvariantCulture)).ToArray();
        Assert.True(toolEvents.Length == 6, "Events: " + string.Join("\n", recorder.Tracks.Select(t => t.ToJsonString())));
        Assert.True(McpValues.Text(toolEvents[0]["properties"]?["tool_status"]) == "success", toolEvents[0].ToJsonString());
        Assert.Equal("lookup", toolEvents[0]["properties"]!["intent"]!.GetValue<string>());
        Assert.Equal("lookup for [email]", toolEvents[0]["properties"]!["call_reason"]!.GetValue<string>());
        Assert.Equal("invalid_request", toolEvents[2]["properties"]!["error_type"]!.GetValue<string>());
        Assert.Equal("Invalid params for [email]", toolEvents[2]["properties"]!["error_message"]!.GetValue<string>());
        Assert.Contains(recorder.Tracks, t => McpValues.Text(t["event"]) == "mcp_resource_read" && McpValues.Text(t["properties"]?["resource_name"]) == "status");
        Assert.Contains(recorder.Tracks, t => McpValues.Text(t["event"]) == "mcp_prompt_used" && McpValues.Text(t["properties"]?["prompt_name"]) == "summary");
        Assert.True(recorder.Tracks.Any(t => McpValues.Text(t["event"]) == "mcp_elicitation_completed" && McpValues.Text(t["properties"]?["elicitation_action"]) == "accept"), string.Join("\n", recorder.Tracks.Select(t => t.ToJsonString())));
        Assert.Contains(recorder.Tracks, t => McpValues.Text(t["event"]) == "record_created" && McpValues.Text(t["properties"]?["tool_name"]) == "echo");
        foreach (var eventName in new[] { "mcp_client_seen", "mcp_feedback_submitted", "mcp_event_subscription_changed", "mcp_event_delivered" }) Assert.Contains(recorder.Tracks, t => McpValues.Text(t["event"]) == eventName);
        Assert.DoesNotContain(recorder.Tracks, t => McpValues.Text(t["event"])?.StartsWith("ai_", StringComparison.Ordinal) == true);
        foreach (var track in recorder.Tracks) Assert.Empty(SchemaValidator.Errors(track));
        Assert.DoesNotContain("never sent", string.Join('\n', recorder.Tracks.Select(t => t.ToJsonString())));
    }

    [Fact]
    public async Task OfficialStreamTransport()
    {
        var recorder = Recorder();
        var toServer = new Pipe(); var toClient = new Pipe();
        var services = new ServiceCollection(); services.AddLogging();
        Configure(services.AddMcpServer(o => o.ServerInfo = new() { Name = "gateway", Version = "1.0.0" }).WithStreamServerTransport(toServer.Reader.AsStream(), toClient.Writer.AsStream()), recorder);
        await using var provider = services.BuildServiceProvider();
        var server = provider.GetRequiredService<McpServer>();
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var run = server.RunAsync(stop.Token);
        await using var client = await McpClient.CreateAsync(new StreamClientTransport(toServer.Writer.AsStream(), toClient.Reader.AsStream()), ClientOptions(), cancellationToken: stop.Token);
        await Exercise(client, recorder, stop.Token);
        await stop.CancelAsync();
        await run;
    }

    [Fact]
    public async Task OfficialStreamableHttpAndPerCallClaims()
    {
        var recorder = Recorder();
        var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions { ContentRootPath = Path.GetDirectoryName(typeof(ServerTests).Assembly.Location) }); builder.Logging.ClearProviders();
        Configure(builder.Services.AddMcpServer(o => o.ServerInfo = new() { Name = "gateway", Version = "1.0.0" }).WithHttpTransport(o => o.Stateless = false), recorder);
        await using var app = builder.Build();
        app.Use((context, next) => { context.User = new ClaimsPrincipal(new ClaimsIdentity([new Claim("sub", "session-user"), new Claim("call-user", context.Request.Headers["X-User"].ToString())], "test")); return next(context); });
        app.MapMcp("/mcp"); app.Urls.Add("http://127.0.0.1:0"); await app.StartAsync(TestContext.Current.CancellationToken);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        using var http = new HttpClient(); http.DefaultRequestHeaders.Add("X-User", "first");
        await using var client = await McpClient.CreateAsync(new HttpClientTransport(new() { Endpoint = new Uri(app.Urls.Single() + "/mcp") }, http), ClientOptions(), cancellationToken: stop.Token);
        http.DefaultRequestHeaders.Remove("X-User"); http.DefaultRequestHeaders.Add("X-User", "second");
        await Exercise(client, recorder, stop.Token);
        Assert.Contains(recorder.Tracks, t => McpValues.Text(t["event"]) == "mcp_client_seen" && McpValues.Text(t["userId"]) == "first");
        Assert.All(recorder.Tracks.Where(t => McpValues.Text(t["event"]) == "mcp_tool_called"), t => Assert.Equal("second", McpValues.Text(t["userId"])));
        await app.StopAsync(TestContext.Current.CancellationToken);
    }
}
