using System.Text.Json.Nodes;
using ModelContextProtocol.Protocol;
using RudderStack.AI.TestKit;
using Xunit;

namespace RudderStack.AI.ModelContextProtocol.Tests;

public sealed class McpConformanceTests
{
    private static readonly string[] Fixtures = ["client-info", "client-user-agent", "identity", "session-id", "traceparent", "caller-model", "agent-text", "error-message", "requested-fields", "derived-session", "resolved-tool-name"];
    public static IEnumerable<TheoryDataRow<string, string>> Cases(string fixture) => Load(fixture).Select(c => new TheoryDataRow<string, string>(c!["name"]!.GetValue<string>(), c.ToJsonString()));
    private static JsonArray Load(string fixture) => JsonNode.Parse(File.ReadAllText(Path.Combine(SpecPaths.Spec, "fixtures", "mcp-" + fixture + "-v0.1.json")))!["cases"]!.AsArray();
    public static IEnumerable<TheoryDataRow<string, string>> ClientInfoCases => Cases("client-info");
    public static IEnumerable<TheoryDataRow<string, string>> UserAgentCases => Cases("client-user-agent");
    public static IEnumerable<TheoryDataRow<string, string>> IdentityCases => Cases("identity");
    public static IEnumerable<TheoryDataRow<string, string>> SessionCases => Cases("session-id");
    public static IEnumerable<TheoryDataRow<string, string>> TraceCases => Cases("traceparent");
    public static IEnumerable<TheoryDataRow<string, string>> ModelCases => Cases("caller-model");
    public static IEnumerable<TheoryDataRow<string, string>> ResolvedToolNameCases => Cases("resolved-tool-name");
    public static IEnumerable<TheoryDataRow<string, string>> AgentCases => Cases("agent-text");
    public static IEnumerable<TheoryDataRow<string, string>> ErrorCases => Cases("error-message");
    public static IEnumerable<TheoryDataRow<string, string>> RequestedFieldsCases => Cases("requested-fields");
    public static IEnumerable<TheoryDataRow<string, string>> DerivedSessionCases => Cases("derived-session");

    [Fact]
    public void EveryFixtureCaseIsEnumerated()
    {
        var paths = Directory.GetFiles(Path.Combine(SpecPaths.Spec, "fixtures"), "mcp-*-v0.1.json").Select(Path.GetFileName).Order().ToArray();
        Assert.Equal(Fixtures.Select(f => "mcp-" + f + "-v0.1.json").Order(), paths);
        Assert.Equal(389, Fixtures.Sum(f => Load(f).Count));
        foreach (var f in Fixtures) Assert.Equal(Load(f).Count, Cases(f).Count());
    }
    [Theory, MemberData(nameof(ClientInfoCases))]
    public void ClientInfo(string name, string json)
    {
        var c = Parse(json);
        var actual = c["field"]!.GetValue<string>() == "client_version" ? McpValues.ClientVersion(McpValues.Text(c["value"])) : McpValues.ClientText(c["value"]);
        Equal(c["expected"], actual is null ? null : JsonValue.Create(actual), name);
    }
    [Theory, MemberData(nameof(UserAgentCases))]
    public void UserAgent(string name, string json)
    {
        var c = Parse(json); var client = McpValues.UserAgent(McpValues.Text(c["user_agent"]));
        JsonObject? actual = client is null ? null : new();
        if (actual is not null) { McpValues.Put(actual, "client_name", client!.Name); McpValues.Put(actual, "client_version", client.Version); }
        Equal(c["expected"], actual, name);
    }
    [Theory, MemberData(nameof(IdentityCases))]
    public Task Identity(string name, string json) => BoundaryTests.Stream(async (server, client, recorder, ct) =>
    {
        Assert.True(await RudderStackAI.FlushAsync(ct: ct));
        var initializedTracks = recorder.Tracks.Count;
        var c = Parse(json); var supplied = c["identity"]!.AsObject();
        var tracking = McpTracking.Owners.GetValue(server.ServerOptions, _ => throw new InvalidOperationException());
        tracking.Options.ClientSeenWindow = TimeSpan.Zero;
        tracking.Options.IdentifyAsync = (_, _) => ValueTask.FromResult<McpIdentity?>(new()
        {
            UserId = McpValues.Text(supplied["user_id"]),
            AnonymousId = McpValues.Text(supplied["anonymous_id"]),
            AccountId = McpValues.Text(supplied["account_id"]),
            OAuthClientId = McpValues.Text(supplied["oauth_client_id"]),
            AuthMethod = McpValues.Text(supplied["auth_method"]),
            Country = McpValues.Text(supplied["country"]),
            TokenScopes = supplied["token_scopes"] is JsonArray scopes ? scopes.Select(McpValues.Text).OfType<string>().ToArray() : null,
        });
        await client.SendRequestAsync(new JsonRpcRequest
        {
            Id = new(100),
            Method = "tools/call",
            Params = new JsonObject
            {
                ["name"] = "echo",
                ["arguments"] = new JsonObject(),
                ["_meta"] = new JsonObject
                {
                    ["io.modelcontextprotocol/clientInfo"] = new JsonObject { ["name"] = "fixture", ["version"] = "1.0.0" },
                    ["io.modelcontextprotocol/protocolVersion"] = "2026-07-28",
                    ["io.modelcontextprotocol/clientCapabilities"] = new JsonObject(),
                },
            }
        }, ct);
        Assert.True(await RudderStackAI.FlushAsync(ct: ct));
        var track = Assert.Single(recorder.Tracks.Skip(initializedTracks), t => McpValues.Text(t["event"]) == "mcp_client_seen");
        var actual = new JsonObject();
        foreach (var pair in supplied)
        {
            var value = pair.Key switch { "user_id" => track["userId"], "anonymous_id" => c["expected"]?["anonymous_id"] is null ? null : track["anonymousId"], _ => track["properties"]?[pair.Key] };
            if (value is not null) actual[pair.Key] = value.DeepClone();
        }
        Equal(c["expected"], actual, name);
    }, protocol: "2026-07-28");
    [Theory, MemberData(nameof(SessionCases))]
    public void SessionId(string name, string json)
    {
        var c = Parse(json); var value = McpValues.SessionId(c["issued"], c["header"]);
        Equal(c["expected"], value is null ? null : JsonValue.Create(value), name);
    }
    [Theory, MemberData(nameof(DerivedSessionCases))]
    public void DerivedSession(string name, string json)
    {
        McpTracking.ResetForTests();
        var labels = new Dictionary<string, string>();
        foreach (var step in Parse(json)["steps"]!.AsArray().OfType<JsonObject>())
        {
            var issued = McpValues.Text(step["issued"]); var header = McpValues.Text(step["header"]);
            string? id, source;
            if (!McpValues.NoSession(issued, header)) { id = McpValues.SessionId(issued, header); source = McpValues.SessionSource(issued, header); }
            else
            {
                var identity = new McpIdentity { UserId = McpValues.Text(step["user_id"]), AnonymousId = McpValues.Text(step["anonymous_id"]), OAuthClientId = McpValues.Text(step["oauth_client_id"]), AccountId = McpValues.Text(step["account_id"]) };
                var client = McpValues.Text(step["client_name"]);
                var derived = McpTracking.Derive(McpValues.Text(step["server_name"]), identity, client, step["meta"] as JsonObject, DateTimeOffset.UnixEpoch.AddMilliseconds(step["at_ms"]!.GetValue<long>()));
                id = derived?.Id; source = derived?.Source;
            }
            var at = name + " @" + step["at_ms"];
            Equal(step["expected_source"], source is null ? null : JsonValue.Create(source), at + " source");
            var expected = McpValues.Text(step["expected_session"]);
            if (expected is not null && expected.StartsWith('@'))
            {
                Assert.True(id is not null && McpValues.Match(id, @"\A[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}\z"), at + ": minted " + id);
                if (labels.TryGetValue(expected, out var known))
                {
                    Assert.Equal(known, id);
                }
                else { Assert.DoesNotContain(id, labels.Values); labels[expected] = id!; }
            }
            else
            {
                Equal(step["expected_session"], id is null ? null : JsonValue.Create(id), at + " session");
            }
        }
    }
    [Fact]
    public void InactivityWindowMatchesTheFixture() => Assert.Equal(1_800_000, JsonNode.Parse(File.ReadAllText(Path.Combine(SpecPaths.Spec, "fixtures", "mcp-derived-session-v0.1.json")))!["inactivity_ms"]!.GetValue<int>());
    [Theory, MemberData(nameof(TraceCases))]
    public void Traceparent(string name, string json)
    {
        var c = Parse(json); Equal(c["expected"], McpValues.Joins(c["meta"]), name);
    }
    [Theory, MemberData(nameof(ModelCases))]
    public void CallerModel(string name, string json)
    {
        var c = Parse(json); var model = McpValues.CallerModel(c["meta"]); Equal(c["expected"], model.Count == 0 ? null : model, name);
    }
    [Theory, MemberData(nameof(ResolvedToolNameCases))]
    public void ResolvedToolName(string name, string json)
    {
        // The .NET callback returns string?, so a non-string `returned` (number, object) cannot be expressed and maps to "returned nothing".
        var c = Parse(json); var value = McpValues.ResolvedToolName(McpValues.Text(c["returned"])); Equal(c["expected"], value is null ? null : JsonValue.Create(value), name);
    }
    [Theory, MemberData(nameof(AgentCases))]
    public void AgentText(string name, string json)
    {
        RudderStackAI.ResetForTests();
        var c = Parse(json); var max = McpValues.Text(c["field"]) == "feedback_text" ? 2000 : 200;
        var value = McpValues.AgentText(McpValues.Text(c["text"]), max, new() { Redact = McpValues.Text(c["redaction"]) != "off" });
        Equal(c["expected"], value is null ? null : JsonValue.Create(value), name);
    }
    [Theory, MemberData(nameof(ErrorCases))]
    public void ErrorMessage(string name, string json)
    {
        RudderStackAI.ResetForTests();
        var c = Parse(json); var value = McpValues.ErrorMessage(c["result"], c["error"], accepted: McpValues.Text(c["write"]) != "fails");
        Equal(c["expected"], value is null ? null : JsonValue.Create(value), name);
    }
    [Theory, MemberData(nameof(RequestedFieldsCases))]
    public void RequestedFields(string name, string json)
    {
        RudderStackAI.ResetForTests();
        var c = Parse(json); Equal(c["expected"], McpValues.RequestedFields(c["params"]), name);
    }
    [Fact]
    public void RequestedFieldsLimitsMatchTheFixture()
    {
        var fixture = JsonNode.Parse(File.ReadAllText(Path.Combine(SpecPaths.Spec, "fixtures", "mcp-requested-fields-v0.1.json")))!;
        Assert.Equal(McpValues.MaxLabelLength, fixture["max_chars"]!.GetValue<int>());
        Assert.Equal(McpValues.MaxListItems, fixture["max_items"]!.GetValue<int>());
    }
    [Fact]
    public void RequestedFieldsRunOnlyTheBuiltInRules()
    {
        var pars = JsonNode.Parse("""{ "requestedSchema": { "properties": { "ann@example.com": {}, "ok": {} } } }""");
        try
        {
            RudderStackAI.ResetForTests(); RudderStackAI.Configure(o => o.Redact = false);
            Equal(new JsonArray("ok"), McpValues.RequestedFields(pars), "redaction off");
            RudderStackAI.ResetForTests(); RudderStackAI.Configure(o => o.RedactHook = _ => "hooked");
            Equal(new JsonArray("ok"), McpValues.RequestedFields(pars), "redact hook");
        }
        finally { RudderStackAI.ResetForTests(); }
    }
    [Fact]
    public void RequestedFieldsLeaveOutANameOverTheMaskingCap()
    {
        var pars = new JsonObject { ["requestedSchema"] = new JsonObject { ["properties"] = new JsonObject { [new string('a', 32_001)] = new JsonObject(), ["ok"] = new JsonObject() } } };
        Equal(new JsonArray("ok"), McpValues.RequestedFields(pars), "over 32,000 code points");
    }
    [Fact]
    public void RequestedFieldsReadNamesThatDifferOnlyByCaseOrRepeat()
    {
        var pars = JsonNode.Parse("""{ "requestedSchema": { "properties": { "ok": {}, "OK": {}, "Ok": {}, "a": {}, "a": {} } } }""", new JsonNodeOptions { PropertyNameCaseInsensitive = true });
        Equal(new JsonArray("OK", "Ok", "a", "ok"), McpValues.RequestedFields(pars), "case-insensitive object");
    }
    private static JsonObject Parse(string json) => JsonNode.Parse(json)!.AsObject();
    private static void Equal(JsonNode? expected, JsonNode? actual, string name) => Assert.True(JsonNode.DeepEquals(expected, actual), name + ": expected " + expected?.ToJsonString() + ", got " + actual?.ToJsonString());
}
