extern alias Rudder;

using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Client;
using RudderStack.AI.TestKit;
using Xunit;

namespace RudderStack.AI.ModelContextProtocol.Tests;

public sealed class DerivedSessionTests
{
    private const string Conversation = "6f1c2a8e-3b4d-4c5e-9f60-718293a4b5c6";
    private const string TokenClientId = "token-client";

    private static async Task<List<JsonObject>> Stateless(Action<RudderStackMcpOptions> extra, string? clientName, JsonObject[] metas, string? tokenClientId = null)
    {
        var recorder = ServerTests.Recorder();
        var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions { ContentRootPath = AppContext.BaseDirectory }); builder.Logging.ClearProviders();
        ServerTests.Configure(builder.Services.AddMcpServer(o => o.ServerInfo = new() { Name = "derived", Version = "1.0.0" }).WithHttpTransport(o => o.Stateless = true), recorder, extra);
        await using var app = builder.Build();
        if (tokenClientId is not null)
        {
            app.Use((context, next) =>
            {
                context.User = new ClaimsPrincipal(new ClaimsIdentity([new Claim("client_id", tokenClientId)], "test"));
                return next(context);
            });
        }
        app.MapMcp("/mcp"); app.Urls.Add("http://127.0.0.1:0");
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken); stop.CancelAfter(TimeSpan.FromSeconds(15));
        await app.StartAsync(stop.Token);
        using var http = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
        http.DefaultRequestHeaders.Accept.ParseAdd("application/json"); http.DefaultRequestHeaders.Accept.ParseAdd("text/event-stream");
        http.DefaultRequestHeaders.Add("Mcp-Protocol-Version", "2026-07-28");
        http.DefaultRequestHeaders.Add("Mcp-Method", "tools/call"); http.DefaultRequestHeaders.Add("Mcp-Name", "echo");
        var id = 1;
        if (clientName is null)
        {
            // An initialize from the same identity is remembered, and fills the client name of later calls that carry none.
            using var init = new HttpRequestMessage(HttpMethod.Post, "/mcp") { Content = JsonContent.Create(new JsonObject { ["jsonrpc"] = "2.0", ["id"] = 100, ["method"] = "initialize", ["params"] = new JsonObject { ["protocolVersion"] = "2025-11-25", ["capabilities"] = new JsonObject(), ["clientInfo"] = new JsonObject { ["name"] = "claude-code", ["version"] = "1.0.0" } } }) };
            init.Headers.Add("Mcp-Protocol-Version", "2025-11-25"); init.Headers.Add("Mcp-Method", "initialize");
            foreach (var h in new[] { "Mcp-Protocol-Version", "Mcp-Method", "Mcp-Name" }) http.DefaultRequestHeaders.Remove(h);
            using var initResponse = await http.SendAsync(init, stop.Token);
            http.DefaultRequestHeaders.Add("Mcp-Protocol-Version", "2026-07-28"); http.DefaultRequestHeaders.Add("Mcp-Method", "tools/call"); http.DefaultRequestHeaders.Add("Mcp-Name", "echo");
            Assert.True(initResponse.IsSuccessStatusCode, await initResponse.Content.ReadAsStringAsync(stop.Token));
            await initResponse.Content.ReadAsStringAsync(stop.Token);
        }
        foreach (var extraMeta in metas)
        {
            var meta = new JsonObject
            {
                ["io.modelcontextprotocol/protocolVersion"] = "2026-07-28",
                ["io.modelcontextprotocol/clientCapabilities"] = new JsonObject(),
            };
            if (clientName is not null) meta["io.modelcontextprotocol/clientInfo"] = new JsonObject { ["name"] = clientName, ["version"] = "1.0.0" };
            foreach (var pair in extraMeta) meta[pair.Key] = pair.Value?.DeepClone();
            using var response = await http.PostAsJsonAsync("/mcp", new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id++, ["method"] = "tools/call", ["params"] = new JsonObject { ["name"] = "echo", ["arguments"] = new JsonObject(), ["_meta"] = meta } }, stop.Token);
            Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync(stop.Token));
            await response.Content.ReadAsStringAsync(stop.Token);
        }
        Assert.True(await RudderStackAI.ShutdownAsync(ct: stop.Token));
        var tracks = recorder.Tracks.ToList();
        foreach (var track in tracks) Assert.Empty(SchemaValidator.Errors(track));
        await app.StopAsync(stop.Token);
        return [.. tracks.Select(t => t.DeepClone().AsObject())];
    }
    private static JsonObject Props(JsonObject track) => track["properties"]!.AsObject();
    private static List<JsonObject> Events(List<JsonObject> tracks, string name) => [.. tracks.Where(t => McpValues.Text(t["event"]) == name).Select(Props)];

    [Fact]
    public async Task StatelessCallWithAClientConversationGetsAHashedId()
    {
        var tracks = await Stateless(_ => { }, "codex-mcp-client", [new JsonObject { ["sessionId"] = Conversation.ToUpperInvariant() }]);
        var expected = "sha256:" + McpValues.Hash("sessionId:" + Conversation)[..16];
        foreach (var name in new[] { "mcp_tool_called", "mcp_client_seen", "record_created" })
        {
            var p = Assert.Single(Events(tracks, name));
            Assert.Equal(expected, McpValues.Text(p["mcp_session_id"])); Assert.Equal("client_conversation", McpValues.Text(p["mcp_session_id_source"]));
        }
        Assert.DoesNotContain(Conversation, string.Join('\n', tracks.Select(t => t.ToJsonString())), StringComparison.OrdinalIgnoreCase);
    }
    [Fact]
    public async Task StatelessCallsWithAnIdentityShareAnInactivitySession()
    {
        var tracks = await Stateless(_ => { }, "claude-code", [[], []]);
        var called = Events(tracks, "mcp_tool_called");
        Assert.Equal(2, called.Count);
        var id = McpValues.Text(called[0]["mcp_session_id"]);
        Assert.Matches(@"\A[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}\z", id);
        Assert.Equal(id, McpValues.Text(called[1]["mcp_session_id"]));
        Assert.All(called, p => Assert.Equal("inactivity", McpValues.Text(p["mcp_session_id_source"])));
        Assert.Equal([0, 1], [.. called.Select(p => p["call_index"]!.GetValue<int>()).Order()]);
        Assert.All(called, p => Assert.NotNull(p["retry_count"]));
        var seen = Assert.Single(Events(tracks, "mcp_client_seen"));
        Assert.Equal(id, McpValues.Text(seen["mcp_session_id"])); Assert.Equal("inactivity", McpValues.Text(seen["mcp_session_id_source"]));
    }
    [Fact]
    public Task AsyncIdentityUsesArrivalForTheInactivitySession() => BoundaryTests.Stream(async (server, client, recorder, ct) =>
    {
        var clock = new Microsoft.Extensions.Time.Testing.FakeTimeProvider(DateTimeOffset.UtcNow);
        var tracker = McpTracking.Owners.GetValue(server.ServerOptions, _ => throw new InvalidOperationException());
        var identity = new McpIdentity { UserId = "inactivity-user" };
        var deferred = new TaskCompletionSource<McpIdentity?>(TaskCreationOptions.RunContinuationsAsynchronously);
        RudderStackAI.Clock = clock;
        try
        {
            tracker.Options.IdentifyAsync = (_, _) => ValueTask.FromResult<McpIdentity?>(identity);
            await client.CallToolAsync("echo", cancellationToken: ct);
            Assert.True(await RudderStackAI.FlushAsync(ct: ct));
            var first = Props(Assert.Single(recorder.Tracks, track => McpValues.Text(track["event"]) == "mcp_tool_called"));
            var session = McpValues.Text(first["mcp_session_id"]);
            Assert.NotNull(session);

            clock.Advance(TimeSpan.FromMinutes(29));
            tracker.Options.IdentifyAsync = (_, _) => new(deferred.Task);
            await client.CallToolAsync("echo", cancellationToken: ct);
            clock.Advance(TimeSpan.FromMinutes(2));
            deferred.SetResult(identity);
            Assert.True(await RudderStackAI.FlushAsync(ct: ct));

            var tracks = recorder.Tracks.ToList();
            string[] eventNames = ["mcp_tool_called", "record_created"];
            foreach (var name in eventNames)
            {
                var events = Events(tracks, name);
                Assert.Equal(2, events.Count);
                Assert.All(events, properties =>
                {
                    Assert.Equal(session, McpValues.Text(properties["mcp_session_id"]));
                    Assert.Equal("inactivity", McpValues.Text(properties["mcp_session_id_source"]));
                });
            }
        }
        finally { deferred.TrySetResult(identity); RudderStackAI.Clock = TimeProvider.System; }
    });
    [Fact]
    public async Task InactivitySessionIsKeyedByTheRememberedClientName()
    {
        var tracks = await Stateless(_ => { }, null, [new JsonObject { ["io.modelcontextprotocol/clientInfo"] = new JsonObject { ["name"] = "claude-code", ["version"] = "1.0.0" } }, []]);
        var called = Events(tracks, "mcp_tool_called");
        Assert.Equal(2, called.Count);
        Assert.All(called, p => Assert.Equal("claude-code", McpValues.Text(p["client_name"])));
        Assert.Equal(McpValues.Text(called[0]["mcp_session_id"]), McpValues.Text(called[1]["mcp_session_id"]));
        Assert.All(called, p => Assert.Equal("inactivity", McpValues.Text(p["mcp_session_id_source"])));
    }
    [Fact]
    public async Task StatelessCallWithoutAnIdentityHasNoSession()
    {
        var tracks = await Stateless(o => o.IdentifyAsync = null, "claude-code", [[]]);
        foreach (var track in tracks) { Assert.Null(Props(track)["mcp_session_id"]); Assert.Null(Props(track)["mcp_session_id_source"]); }
    }
    [Theory]
    [InlineData("")]
    [InlineData(" \t ")]
    [InlineData("\u00a0\u2003")]
    public async Task StatelessCallWithBlankIdentifiedOAuthClientIdHasNoOAuthClientIdOrSession(string oauthClientId)
    {
        var tracks = await Stateless(o => o.IdentifyAsync = (_, _) => ValueTask.FromResult<McpIdentity?>(new() { OAuthClientId = oauthClientId }),
            "claude-code", [[]], TokenClientId);
        var called = Assert.Single(Events(tracks, "mcp_tool_called"));
        Assert.All(tracks, track => Assert.False(Props(track).ContainsKey("oauth_client_id")));
        Assert.False(called.ContainsKey("mcp_session_id"));
    }
    [Fact]
    public async Task StatelessCallWithOmittedIdentifiedOAuthClientIdUsesTokenClientIdForInactivitySession()
    {
        var tracks = await Stateless(o => o.IdentifyAsync = (_, _) => ValueTask.FromResult<McpIdentity?>(new()),
            "claude-code", [[]], TokenClientId);
        var called = Assert.Single(Events(tracks, "mcp_tool_called"));
        Assert.Equal(TokenClientId, McpValues.Text(called["oauth_client_id"]));
        Assert.NotNull(called["mcp_session_id"]);
        Assert.Equal("inactivity", McpValues.Text(called["mcp_session_id_source"]));
    }
    [Fact]
    public Task StdioCallWithAnIdentityGetsAnInactivitySession() => BoundaryTests.Stream(async (_, client, recorder, ct) =>
    {
        await client.CallToolAsync("echo", cancellationToken: ct);
        Assert.True(await RudderStackAI.FlushAsync(ct: ct));
        var p = Props(Assert.Single(recorder.Tracks, t => McpValues.Text(t["event"]) == "mcp_tool_called"));
        Assert.Equal("inactivity", McpValues.Text(p["mcp_session_id_source"])); Assert.NotNull(p["mcp_session_id"]);
    });
    [Fact]
    public Task DerivedSessionCountsAcrossAnElicitationRetry() => BoundaryTests.Stream(async (_, client, recorder, ct) =>
    {
        McpTracking.ResetForTests();
        var meta = new JsonObject
        {
            ["io.modelcontextprotocol/protocolVersion"] = "2026-07-28",
            ["io.modelcontextprotocol/clientInfo"] = new JsonObject { ["name"] = "claude-code", ["version"] = "1.0.0" },
            ["io.modelcontextprotocol/clientCapabilities"] = new JsonObject { ["elicitation"] = new JsonObject { ["form"] = new JsonObject() } },
        };
        var id = 100;
        foreach (var mode in new[] { null, "elicit", null })
        {
            var args = new JsonObject(); if (mode is not null) args["mode"] = mode;
            await client.SendRequestAsync(new JsonRpcRequest { Id = new RequestId(id++), Method = "tools/call", Params = new JsonObject { ["name"] = "echo", ["arguments"] = args, ["_meta"] = meta.DeepClone() } }, ct);
        }
        Assert.True(await RudderStackAI.FlushAsync(ct: ct));
        var called = recorder.Tracks.Where(t => McpValues.Text(t["event"]) == "mcp_tool_called").Select(Props).ToList();
        Assert.Equal(3, called.Count);
        Assert.Equal([0, 1, 2], [.. called.Select(p => p["call_index"]!.GetValue<int>()).Order()]);
        Assert.Single(called.Select(p => McpValues.Text(p["mcp_session_id"])).Distinct());
    }, protocol: "2026-07-28");
    [Fact]
    public void EmptyUserIdCountsAsAbsentAndAnActiveKeyStaysNewest()
    {
        McpTracking.ResetForTests();
        var now = DateTimeOffset.UnixEpoch;
        Assert.Null(McpTracking.Derive("s", new McpIdentity { UserId = "" }, "claude-code", null, now));
        var a = McpTracking.Derive("s", new McpIdentity { UserId = "", AnonymousId = "a" }, "claude-code", null, now)!.Value.Id;
        var b = McpTracking.Derive("s", new McpIdentity { UserId = "", AnonymousId = "b" }, "claude-code", null, now)!.Value.Id;
        Assert.NotEqual(a, b);
        for (var i = 0; i < 10_000; i++)
        {
            McpTracking.Derive("s", new McpIdentity { UserId = "fill" + i }, "claude-code", null, now);
            if (i % 1000 == 0) Assert.Equal(a, McpTracking.Derive("s", new McpIdentity { AnonymousId = "a" }, "claude-code", null, now)!.Value.Id);
        }
        Assert.Equal(a, McpTracking.Derive("s", new McpIdentity { AnonymousId = "a" }, "claude-code", null, now)!.Value.Id);
        Assert.NotEqual(b, McpTracking.Derive("s", new McpIdentity { AnonymousId = "b" }, "claude-code", null, now)!.Value.Id);
    }
    [Fact]
    public Task LateElicitationAnswerCountsInTheNewSessionWithoutARetry()
    {
        var clock = new Microsoft.Extensions.Time.Testing.FakeTimeProvider(DateTimeOffset.UtcNow); var asked = 0;
        return BoundaryTests.Stream(async (_, client, recorder, ct) =>
        {
            RudderStackAI.Clock = clock;
            try
            {
                var meta = new JsonObject
                {
                    ["io.modelcontextprotocol/protocolVersion"] = "2026-07-28",
                    ["io.modelcontextprotocol/clientInfo"] = new JsonObject { ["name"] = "claude-code", ["version"] = "1.0.0" },
                    ["io.modelcontextprotocol/clientCapabilities"] = new JsonObject { ["elicitation"] = new JsonObject { ["form"] = new JsonObject() } },
                };
                var id = 100;
                foreach (var mode in new[] { null, "elicit", "elicit" })
                {
                    var args = new JsonObject(); if (mode is not null) args["mode"] = mode;
                    await client.SendRequestAsync(new JsonRpcRequest { Id = new RequestId(id++), Method = "tools/call", Params = new JsonObject { ["name"] = "echo", ["arguments"] = args, ["_meta"] = meta.DeepClone() } }, ct);
                }
                Assert.True(await RudderStackAI.FlushAsync(ct: ct));
                var called = recorder.Tracks.Where(t => McpValues.Text(t["event"]) == "mcp_tool_called").Select(Props).ToList();
                Assert.Equal(3, called.Count);
                var sessions = called.Select(p => McpValues.Text(p["mcp_session_id"])).ToList();
                Assert.Equal(sessions[1], sessions[2]); Assert.NotEqual(sessions[0], sessions[1]);
                Assert.Equal([0, 0, 1], called.Select(p => p["call_index"]!.GetValue<int>()));
                Assert.All(called.Skip(1), p => Assert.Null(p["retry_count"]));
                // The late answer must not count toward the new session's retry hashes: the identical next call is its first.
                Assert.Equal(1, Assert.Single(McpTracking.counters.Single(c => c.Key.Contains(sessions[1]!)).Value.Hashes).Value);
            }
            finally { RudderStackAI.Clock = TimeProvider.System; }
        }, protocol: "2026-07-28", clientConfigure: o => o.Handlers = new() { ElicitationHandler = (_, _) => { if (Interlocked.Increment(ref asked) == 1) clock.Advance(TimeSpan.FromMinutes(31)); return ValueTask.FromResult(new ElicitResult { Action = "accept" }); } });
    }
    [Fact]
    public void BlankUserIdCountsAsAbsentWhenPickingTheDerivedSession()
    {
        McpTracking.ResetForTests();
        var now = DateTimeOffset.UnixEpoch;
        Assert.Null(McpTracking.Derive("s", new McpIdentity { UserId = " " }, "claude-code", null, now));
        Assert.Null(McpTracking.Derive("s", new McpIdentity { UserId = "\u0085\u3000", AnonymousId = " " }, "claude-code", null, now));
        var a = McpTracking.Derive("s", new McpIdentity { UserId = " ", AnonymousId = "anon-a" }, "claude-code", null, now)!.Value.Id;
        var b = McpTracking.Derive("s", new McpIdentity { UserId = " ", AnonymousId = "anon-b" }, "claude-code", null, now)!.Value.Id;
        Assert.NotEqual(a, b);
        Assert.Equal(a, McpTracking.Derive("s", new McpIdentity { UserId = " ", AnonymousId = "anon-a" }, "claude-code", null, now)!.Value.Id);
    }
    [Fact]
    public void OAuthClientIdsDifferingAfterCharacter256GetDifferentSessions()
    {
        McpTracking.ResetForTests();
        var now = DateTimeOffset.UnixEpoch; var prefix = new string('c', 256);
        Assert.NotEqual(McpTracking.Derive("s", new McpIdentity { OAuthClientId = prefix + "a" }, "claude-code", null, now)!.Value.Id, McpTracking.Derive("s", new McpIdentity { OAuthClientId = prefix + "b" }, "claude-code", null, now)!.Value.Id);
    }
    [Fact]
    public async Task IssuedSessionIsSentAsTransport()
    {
        var recorder = ServerTests.Recorder();
        var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions { ContentRootPath = AppContext.BaseDirectory }); builder.Logging.ClearProviders();
        ServerTests.Configure(builder.Services.AddMcpServer(o => o.ServerInfo = new() { Name = "issued", Version = "1.0.0" }).WithHttpTransport(o => o.Stateless = false), recorder);
        await using var app = builder.Build(); app.MapMcp("/mcp"); app.Urls.Add("http://127.0.0.1:0");
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken); stop.CancelAfter(TimeSpan.FromSeconds(15));
        await app.StartAsync(stop.Token);
        await using var client = await McpClient.CreateAsync(new HttpClientTransport(new() { Endpoint = new Uri(app.Urls.Single() + "/mcp") }), ServerTests.ClientOptions(), cancellationToken: stop.Token);
        await client.CallToolAsync("echo", cancellationToken: stop.Token);
        Assert.True(await RudderStackAI.FlushAsync(ct: stop.Token));
        var p = Props(Assert.Single(recorder.Tracks, t => McpValues.Text(t["event"]) == "mcp_tool_called"));
        Assert.Equal("transport", McpValues.Text(p["mcp_session_id_source"])); Assert.Equal(client.SessionId, McpValues.Text(p["mcp_session_id"]));
        await client.DisposeAsync(); await app.StopAsync(stop.Token);
    }
}
