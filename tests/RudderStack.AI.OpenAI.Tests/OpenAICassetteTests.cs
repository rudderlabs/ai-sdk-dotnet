#pragma warning disable xUnit1051 // The helpers take their own tokens.
using System.ClientModel.Primitives;
using System.Net.ServerSentEvents;
using System.Text.Json;
using System.Text.Json.Nodes;
using RudderStack.AI.TestKit;
using Xunit;
using static RudderStack.AI.OpenAI.Tests.Wire;

namespace RudderStack.AI.OpenAI.Tests;

// The recorded provider traffic of cassette-conformance-v0.1.json (CASSETTE-FORMAT.md) replayed through the policy: each
// interaction is sent as a call, and the answer's events must match the cassette's provider facts.
public sealed class OpenAICassetteTests : IDisposable
{
    private const string FixtureName = "cassette-conformance-v0.1.json";

    private readonly Rig rig = new();

    public void Dispose() => rig.Dispose();

    // The `facts` vectors whose recorded traffic is all on OpenAI routes, by name.
    public static TheoryData<string> Cassettes() => [.. Vectors().Where(v => IsOpenAI(v.Cassette)).Select(v => v.Name)];

    [Fact]
    public void Cassettes_CountOfOpenAIRoutesRunIsAsserted()
    {
        var names = Vectors().Where(v => IsOpenAI(v.Cassette)).Select(v => v.Name).ToList();
        foreach (var required in new[] { "python-openai-quickstart", "python-openrouter-quickstart", "node-openai", "node-openai-responses", "node-openrouter", "node-azure-openai", "node-litellm-proxy" })
        {
            Assert.Contains(names, n => n.StartsWith(required + ":", StringComparison.Ordinal));
        }
        Assert.True(names.Count >= 12, $"{names.Count} OpenAI-route cassettes");
        // Every other cassette has traffic on a route this package does not wrap (Anthropic, Gemini, Bedrock, Vertex).
        foreach (var other in Vectors().Where(v => !IsOpenAI(v.Cassette)))
        {
            Assert.Contains(other.Calls, c => !((string)c!["api"]!).StartsWith("openai.", StringComparison.Ordinal));
        }
    }

    [Theory]
    [MemberData(nameof(Cassettes))]
    public async Task Cassette_ThroughPolicy_MatchesProviderFacts(string name)
    {
        var vector = Vectors().Single(v => v.Name == name);
        var interactions = vector.Cassette["interactions"]!.AsArray().Select(i => i!.AsObject()).ToList();
        var azure = name.Contains("azure", StringComparison.Ordinal);
        var options = rig.Options();
        options.Endpoint = new Uri(azure ? "http://support.openai.azure.com/" : "http://mock.test/");
        foreach (var i in interactions) rig.Script(Route(i), Reply(i));

        await RudderStackAI.RunInteractionAsync(new() { UserId = "u" }, async interaction =>
        {
            foreach (var i in interactions)
            {
                var response = i["response"]!.AsObject();
                var streamed = response.ContainsKey("events");
                var chat = Route(i) == "openai.chat";
                var body = chat
                    ? $$"""{"model":"m","messages":[{"role":"user","content":"hi"}],"stream":{{(streamed ? "true" : "false")}}}"""
                    : $$"""{"model":"m","input":"hi","stream":{{(streamed ? "true" : "false")}}}""";
                var path = i["request"]!["path"]!.GetValue<string>().TrimStart('/');
                try
                {
                    using var raw = (await OpenAICallOps.SendPipelineAsync(options, path, Body(body), new RequestOptions { BufferResponse = !streamed })).GetRawResponse();
                    if (!streamed) _ = raw.Content;
                    else await foreach (var item in SseParser.Create(raw.ContentStream!).EnumerateAsync()) _ = item;
                }
                catch (System.ClientModel.ClientResultException)
                {
                    // A recorded HTTP error reaches the app; the call is still reported.
                }
            }
        });

        var answer = await rig.ResponseAsync();
        var calls = vector.Calls.Select(c => c!.AsObject()).ToList();
        Assert.Equal(calls.Count, (long)answer["llm_call_count"]!);
        Assert.Equal(calls.Sum(c => (long)c["usage"]!["input"]!), (long)answer["total_input_tokens"]!);
        Assert.Equal(calls.Sum(c => (long)c["usage"]!["output"]!), (long)answer["total_output_tokens"]!);
        Assert.Equal(calls.Sum(c => (long)c["usage"]!["cached"]!), (long)answer["total_cached_input_tokens"]!);
        Assert.Equal(calls.Sum(c => c["tools"]!.AsArray().Count), answer["tool_call_count"]!.GetValue<long>());
        // A last answer cut off by the token limit ends the answer incomplete (a finish_reason of length).
        var last = calls[^1];
        Assert.Equal((string?)last["status"] != "success" ? "error" : (string?)last["finish_reason"] == "length" ? "incomplete" : "success", (string?)answer["response_status"]);

        var events = rig.Recorder.Named("ai_llm_response_received");
        Assert.Equal(calls.Count, events.Count);
        for (var n = 0; n < calls.Count; n++)
        {
            if ((string?)calls[n]["status"] != "success") continue;
            Assert.Equal((string?)calls[n]["finish_reason"], (string?)events[n]["finish_reason"]);
            var served = (string)calls[n]["model"]!;
            Assert.True(served.EndsWith((string)events[n]["model"]!, StringComparison.Ordinal), $"{served} vs {events[n]["model"]}");
        }
    }

    private static string Route(JsonObject interaction) =>
        interaction["request"]!["path"]!.GetValue<string>().Split('?')[0].EndsWith("/responses", StringComparison.Ordinal) ? "openai.responses" : "openai.chat";

    private static bool IsOpenAI(JsonObject cassette) => cassette["interactions"]!.AsArray().All(i =>
    {
        var path = i!["request"]!["path"]!.GetValue<string>().Split('?')[0];
        return path.EndsWith("/chat/completions", StringComparison.Ordinal) || path.EndsWith("/responses", StringComparison.Ordinal);
    });

    // A recorded response as a mock reply: its status, its kept headers, and its body or events.
    private static JsonElement Reply(JsonObject interaction)
    {
        var response = interaction["response"]!.AsObject();
        var reply = new JsonObject { ["status"] = response["status"]!.DeepClone() };
        if (response["headers"] is JsonObject headers) reply["headers"] = headers.DeepClone();
        if (response["events"] is JsonArray events)
        {
            reply["sse"] = new JsonArray([.. events.Select(e => (JsonNode)new JsonObject
            {
                ["event"] = e!["event"]?.DeepClone(),
                ["data"] = e["payload"]!.DeepClone(),
            })]);
        }
        else
        {
            reply["json"] = response["body"]!.DeepClone();
        }
        return J(reply.ToJsonString());
    }

    private sealed record Vector(string Name, JsonObject Cassette, JsonArray Calls);

    private static List<Vector> Vectors()
    {
        var fixture = JsonNode.Parse(File.ReadAllText(Path.Combine(SpecPaths.Spec, "fixtures", FixtureName)))!;
        return [.. fixture["facts"]!.AsArray().Select(f =>
        {
            var cassette = f!["cassette"]!;
            var loaded = cassette is JsonValue v
                ? JsonNode.Parse(File.ReadAllText(Path.Combine(SpecPaths.Spec, "fixtures", "cassettes", v.GetValue<string>())))!.AsObject()
                : cassette.AsObject();
            var name = (cassette is JsonValue c ? Path.GetFileNameWithoutExtension(c.GetValue<string>()) : "inline") + ": " + f["name"]!.GetValue<string>();
            return new Vector(name, loaded, f["calls"]!.AsArray());
        })];
    }
}
