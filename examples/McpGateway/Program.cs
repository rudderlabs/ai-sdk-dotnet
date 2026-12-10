using System.Security.Claims;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using RudderStack.AI;
using RudderStack.AI.Examples;
using RudderStack.AI.Examples.McpGateway;
using RudderStack.AI.ModelContextProtocol;

using var host = ExampleHost.Create(args, needsOpenAI: false);
var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions { ContentRootPath = AppContext.BaseDirectory });
builder.Logging.ClearProviders();
builder.Services.AddMcpServer(o => o.ServerInfo = new() { Name = "mcp-gateway", Version = "1.0.0" })
    .WithHttpTransport(o => o.Stateless = false)
    .WithTools<GatewayTools>()
    .WithListResourcesHandler((_, _) => ValueTask.FromResult(new ListResourcesResult { Resources = [new Resource { Name = "status", Uri = "gateway://status" }] }))
    .WithReadResourceHandler((_, _) => ValueTask.FromResult(new ReadResourceResult { Contents = [new TextResourceContents { Uri = "gateway://status", Text = "ready" }] }))
    .WithListPromptsHandler((_, _) => ValueTask.FromResult(new ListPromptsResult { Prompts = [new Prompt { Name = "summarize_status" }] }))
    .WithGetPromptHandler((_, _) => ValueTask.FromResult(new GetPromptResult { Messages = [new PromptMessage { Role = Role.User, Content = new TextContentBlock { Text = "Summarize the gateway status." } }] }))
    .WithRudderStack(o =>
    {
        o.Analytics = host.Client;
        o.IdentifyAsync = (request, _) => ValueTask.FromResult<McpIdentity?>(new() { UserId = request.User?.FindFirst("sub")?.Value, AccountId = "example-workspace" });
    });
await using var app = builder.Build();
// Stands in for the app's real authentication in --check; --live has none, so it never trusts a client-sent header.
if (!host.Live)
{
    app.Use((context, next) =>
    {
        if (context.Request.Headers["X-User-Id"].ToString() is { Length: > 0 } user)
            context.User = new ClaimsPrincipal(new ClaimsIdentity([new Claim("sub", user)], "example"));
        return next(context);
    });
}
app.MapMcp("/mcp");
if (host.Live)
{
    try { await app.RunAsync(); }
    finally { await RudderStackAI.ShutdownAsync(); }
    return 0;
}

app.Urls.Add("http://127.0.0.1:0");
await app.StartAsync();
try
{
    await using var client = await McpClient.CreateAsync(new HttpClientTransport(new()
    {
        Endpoint = new Uri(app.Urls.Single() + "/mcp"),
        AdditionalHeaders = new Dictionary<string, string> { ["X-User-Id"] = "example-user" },
    }), new McpClientOptions { ClientInfo = new() { Name = "gateway-check", Version = "1.0.0" }, ProtocolVersion = "2025-11-25" });
    await client.ListToolsAsync(); await client.ListResourcesAsync(); await client.ListPromptsAsync();
    await client.CallToolAsync("echo", new Dictionary<string, object?> { ["text"] = "hello" });
    await client.CallToolAsync("add", new Dictionary<string, object?> { ["left"] = 2, ["right"] = 3 });
    await client.ReadResourceAsync("gateway://status");
    await client.GetPromptAsync("summarize_status");
}
finally
{
    await app.StopAsync();
    await RudderStackAI.ShutdownAsync();
}
host.Check(host.EventsNamed("mcp_client_seen").Count == 1, "one initialized client");
host.Check(host.EventsNamed("mcp_tool_called").Count == 2, "two tool calls");
host.Check(host.EventsNamed("mcp_resource_read").Count == 1, "one resource read");
host.Check(host.EventsNamed("mcp_prompt_used").Count == 1, "one prompt retrieval");
host.Check(host.Events.All(e => e.Event.StartsWith("mcp_", StringComparison.Ordinal)), "zero LLM calls or AI interactions");
return host.Finish(deliveryMessage: "MCP gateway check passed: five MCP events, zero LLM calls.");
