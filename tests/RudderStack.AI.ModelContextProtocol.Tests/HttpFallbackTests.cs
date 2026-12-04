extern alias Rudder;

using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using RudderStack.AI.TestKit;
using Xunit;

namespace RudderStack.AI.ModelContextProtocol.Tests;

public sealed class HttpFallbackTests
{
    [Fact]
    public async Task StatelessFeedbackResponseReachesOfficialClient()
    {
        var recorder = ServerTests.Recorder();
        var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions { ContentRootPath = AppContext.BaseDirectory }); builder.Logging.ClearProviders();
        ServerTests.Configure(builder.Services.AddMcpServer().WithHttpTransport(o => o.Stateless = true), recorder);
        await using var app = builder.Build(); app.MapMcp("/mcp"); app.Urls.Add("http://127.0.0.1:0");
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await app.StartAsync(stop.Token);
        await using var client = await McpClient.CreateAsync(new HttpClientTransport(new() { Endpoint = new Uri(app.Urls.Single() + "/mcp") }), ServerTests.ClientOptions(), cancellationToken: stop.Token);
        await client.ListToolsAsync(cancellationToken: stop.Token);
        var result = await client.CallToolAsync("submit_feedback", new Dictionary<string, object?> { ["category"] = "positive_feedback", ["feedback"] = "Works well" }, cancellationToken: stop.Token);
        Assert.NotEqual(true, result.IsError);
        Assert.Contains("Sent to the server owner", Assert.IsType<TextContentBlock>(Assert.Single(result.Content)).Text);
        Assert.True(await RudderStackAI.FlushAsync(ct: stop.Token));
        Assert.Single(recorder.Tracks, t => McpValues.Text(t["event"]) == "mcp_feedback_submitted");
        await client.DisposeAsync(); await app.StopAsync(stop.Token);
    }

    [Fact]
    public async Task StatelessHttpUsesSafeUserAgentAndHeaderSessionFallback()
    {
        var recorder = ServerTests.Recorder();
        var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions { ContentRootPath = AppContext.BaseDirectory }); builder.Logging.ClearProviders();
        ServerTests.Configure(builder.Services.AddMcpServer(o => o.ServerInfo = new() { Name = "http-fallback", Version = "1.0.0" }).WithHttpTransport(o => o.Stateless = true), recorder);
        await using var app = builder.Build(); app.MapMcp("/mcp"); app.Urls.Add("http://127.0.0.1:0");
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken); stop.CancelAfter(TimeSpan.FromSeconds(15));
        await app.StartAsync(stop.Token);
        using var http = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
        http.DefaultRequestHeaders.Accept.ParseAdd("application/json"); http.DefaultRequestHeaders.Accept.ParseAdd("text/event-stream");
        http.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", "Cursor/1.7.4 jane@example.com");
        http.DefaultRequestHeaders.Add("Mcp-Protocol-Version", "2026-07-28");
        http.DefaultRequestHeaders.Add("Mcp-Method", "tools/call"); http.DefaultRequestHeaders.Add("Mcp-Name", "echo");
        http.DefaultRequestHeaders.Add("Mcp-Session-Id", "ca761232-ed42-11ce-bacd-00aa0057b223");
        var meta = new JsonObject
        {
            ["io.modelcontextprotocol/protocolVersion"] = "2026-07-28",
            ["io.modelcontextprotocol/clientInfo"] = new JsonObject { ["name"] = " ", ["version"] = " " },
            ["io.modelcontextprotocol/clientCapabilities"] = new JsonObject(),
            ["io.modelcontextprotocol/aiInvocation"] = new JsonObject { ["model"] = "gpt-4.1" },
            ["traceparent"] = "00-4bf92f3577b34da6a3ce929d0e0e4736-00f067aa0ba902b7-01",
        };
        using var response = await http.PostAsJsonAsync("/mcp", new JsonObject { ["jsonrpc"] = "2.0", ["id"] = "raw-sensitive-id", ["method"] = "tools/call", ["params"] = new JsonObject { ["name"] = "echo", ["arguments"] = new JsonObject(), ["_meta"] = meta } }, stop.Token);
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync(stop.Token));
        await response.Content.ReadAsStringAsync(stop.Token);
        Assert.True(await RudderStackAI.ShutdownAsync(ct: stop.Token));
        var p = Assert.Single(recorder.Tracks, t => McpValues.Text(t["event"]) == "mcp_tool_called")["properties"]!.AsObject();
        Assert.Equal("Cursor", McpValues.Text(p["client_name"])); Assert.Equal("1.7.4", McpValues.Text(p["client_version"]));
        Assert.Equal("gpt-4.1", McpValues.Text(p["caller_model"])); Assert.Equal("4bf92f3577b34da6a3ce929d0e0e4736", McpValues.Text(p["trace_id"]));
        Assert.Equal("ca761232-ed42-11ce-bacd-00aa0057b223", McpValues.Text(p["mcp_session_id"])); Assert.Equal(0, p["call_index"]!.GetValue<int>());
        Assert.StartsWith("sha256:", McpValues.Text(p["request_id"]));
        foreach (var track in recorder.Tracks) Assert.Empty(SchemaValidator.Errors(track));
        Assert.DoesNotContain("jane@example.com", string.Join('\n', recorder.Tracks.Select(t => t.ToJsonString())));
        await app.StopAsync(stop.Token);
    }
}
