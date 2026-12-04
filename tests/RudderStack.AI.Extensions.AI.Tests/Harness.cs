using System.ClientModel;
using System.ClientModel.Primitives;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.AI;
using OpenAI;
using RudderStack.AI.TestKit;
using RudderStack.AI.Testing;
using Xunit;

namespace RudderStack.AI.Extensions.AI.Tests;

/// <summary>The real OpenAI client as an <see cref="IChatClient"/>, over the scripted mock server.</summary>
internal static class Harness
{
    internal static IChatClient OpenAiOver(MockLlmHandler llm, string model = "gpt-4.1-mini")
    {
        // The mock outlives the client: it is not disposed with the HttpClient.
        var http = new HttpClient(llm, disposeHandler: false);
        var options = new OpenAIClientOptions
        {
            Endpoint = new Uri("http://mock.test/v1"),
            Transport = new HttpClientPipelineTransport(http),
            RetryPolicy = new ClientRetryPolicy(0),
        };
        return new OpenAIClient(new ApiKeyCredential("key"), options).GetChatClient(model).AsIChatClient();
    }

    internal static Recorder Configure(Action<AIOptions>? configure = null)
    {
        var recorder = new Recorder();
        RudderStackAI.Configure(o =>
        {
            o.Analytics = recorder;
            configure?.Invoke(o);
        });
        return recorder;
    }

    internal static List<JsonObject> Named(this Recorder recorder, string name) =>
        [.. recorder.Tracks.Where(t => (string?)t["event"] == name).Select(t => t["properties"]!.AsObject())];

    internal static JsonObject Response(this Recorder recorder) => Assert.Single(recorder.Named("ai_response_received"));

    internal static JsonElement Element(string json) => JsonSerializer.Deserialize<JsonElement>(json);

    internal const string DefaultUsage = """{"prompt_tokens":10,"completion_tokens":5,"total_tokens":15}""";

    private static JsonElement ToElement(JsonNode node) => JsonSerializer.Deserialize<JsonElement>(node.ToJsonString());

    /// <summary>A scripted Chat Completions reply; <paramref name="message"/> is the assistant message's JSON.</summary>
    internal static JsonElement Completion(string id, string message, string finish, string? usage = DefaultUsage, string model = "gpt-4.1-mini")
    {
        var body = new JsonObject
        {
            ["id"] = id,
            ["object"] = "chat.completion",
            ["created"] = 1,
            ["model"] = model,
            ["choices"] = new JsonArray(new JsonObject { ["index"] = 0, ["message"] = JsonNode.Parse(message), ["finish_reason"] = finish }),
        };
        if (usage is not null) body["usage"] = JsonNode.Parse(usage);
        return ToElement(new JsonObject { ["json"] = body });
    }

    internal static JsonElement Text(string id, string text, string? usage = DefaultUsage) =>
        Completion(id, new JsonObject { ["role"] = "assistant", ["content"] = text }.ToJsonString(), "stop", usage);

    internal static JsonElement ToolCallReply(string id, string callId, string name, string arguments = "{}", string? usage = DefaultUsage)
    {
        var message = new JsonObject
        {
            ["role"] = "assistant",
            ["content"] = null,
            ["tool_calls"] = new JsonArray(new JsonObject
            {
                ["id"] = callId,
                ["type"] = "function",
                ["function"] = new JsonObject { ["name"] = name, ["arguments"] = arguments },
            }),
        };
        return Completion(id, message.ToJsonString(), "tool_calls", usage);
    }

    /// <summary>A streamed reply: each chunk is the extra JSON properties of one <c>chat.completion.chunk</c>.</summary>
    internal static JsonElement Stream(string id, params string[] chunks)
    {
        var events = new JsonArray();
        foreach (var chunk in chunks)
        {
            var data = JsonNode.Parse("{" + chunk + "}")!.AsObject();
            data["id"] = id;
            data["object"] = "chat.completion.chunk";
            data["created"] = 1;
            data["model"] = "gpt-4.1-mini";
            events.Add(new JsonObject { ["data"] = data });
        }
        events.Add(new JsonObject { ["data"] = "[DONE]" });
        return ToElement(new JsonObject { ["sse"] = events });
    }

    internal static string Delta(string delta, string? finish = null) =>
        "\"choices\":[{\"index\":0,\"delta\":" + delta + ",\"finish_reason\":" + (finish is null ? "null" : "\"" + finish + "\"") + "}]";

    internal const string UsageChunk = """
        "choices":[],"usage":{"prompt_tokens":10,"completion_tokens":5,"total_tokens":15}
        """;
}
