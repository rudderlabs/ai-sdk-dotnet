using System.Text.Json.Nodes;
using RudderStack.AI.TestKit;
using Xunit;

namespace RudderStack.AI.ModelContextProtocol.Tests;

public sealed class McpConformanceTests
{
    private static readonly string[] Fixtures = ["client-info", "client-user-agent", "identity", "session-id", "traceparent", "caller-model", "agent-text", "error-message"];
    public static IEnumerable<TheoryDataRow<string, string>> Cases(string fixture) => Load(fixture).Select(c => new TheoryDataRow<string, string>(c!["name"]!.GetValue<string>(), c.ToJsonString()));
    private static JsonArray Load(string fixture) => JsonNode.Parse(File.ReadAllText(Path.Combine(SpecPaths.Spec, "fixtures", "mcp-" + fixture + "-v0.1.json")))!["cases"]!.AsArray();
    public static IEnumerable<TheoryDataRow<string, string>> ClientInfoCases => Cases("client-info");
    public static IEnumerable<TheoryDataRow<string, string>> UserAgentCases => Cases("client-user-agent");
    public static IEnumerable<TheoryDataRow<string, string>> IdentityCases => Cases("identity");
    public static IEnumerable<TheoryDataRow<string, string>> SessionCases => Cases("session-id");
    public static IEnumerable<TheoryDataRow<string, string>> TraceCases => Cases("traceparent");
    public static IEnumerable<TheoryDataRow<string, string>> ModelCases => Cases("caller-model");
    public static IEnumerable<TheoryDataRow<string, string>> AgentCases => Cases("agent-text");
    public static IEnumerable<TheoryDataRow<string, string>> ErrorCases => Cases("error-message");

    [Fact]
    public void EveryFixtureCaseIsEnumerated()
    {
        var paths = Directory.GetFiles(Path.Combine(SpecPaths.Spec, "fixtures"), "mcp-*-v0.1.json").Select(Path.GetFileName).Order().ToArray();
        Assert.Equal(Fixtures.Select(f => "mcp-" + f + "-v0.1.json").Order(), paths);
        Assert.Equal(302, Fixtures.Sum(f => Load(f).Count));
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
    public void Identity(string name, string json)
    {
        var c = Parse(json); var actual = new JsonObject();
        foreach (var pair in c["identity"]!.AsObject())
        {
            if (pair.Key == "token_scopes")
            {
                if (pair.Value is JsonArray a) actual[pair.Key] = McpValues.Names(a.Select(McpValues.Text).OfType<string>().Select(s => s.Trim()).Where(s => s.Length > 0));
            }
            else
            {
                McpValues.Put(actual, pair.Key, McpValues.Opaque(McpValues.Text(pair.Value), pair.Key is "auth_method" or "country" ? 64 : 256));
            }
        }
        Equal(c["expected"], actual, name);
    }
    [Theory, MemberData(nameof(SessionCases))]
    public void SessionId(string name, string json)
    {
        var c = Parse(json); var value = McpValues.SessionId(c["issued"], c["header"]);
        Equal(c["expected"], value is null ? null : JsonValue.Create(value), name);
    }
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
    private static JsonObject Parse(string json) => JsonNode.Parse(json)!.AsObject();
    private static void Equal(JsonNode? expected, JsonNode? actual, string name) => Assert.True(JsonNode.DeepEquals(expected, actual), name + ": expected " + expected?.ToJsonString() + ", got " + actual?.ToJsonString());
}
