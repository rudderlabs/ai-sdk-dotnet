using System.ClientModel;
using System.ClientModel.Primitives;
using System.Text.Json;
using System.Text.Json.Nodes;
using OpenAI;
using OpenAI.Chat;
using RudderStack.AI.TestKit;
using RudderStack.AI.Testing;
using Xunit;

namespace RudderStack.AI.OpenAI.Tests;

// A mock LLM, a recorder as the configured RudderStack client, and clients wired to both.
internal sealed class Rig : IDisposable
{
    internal Rig(Action<AIOptions>? configure = null)
    {
        RudderStackAI.ResetForTests();
        Recorder = new Recorder();
        RudderStackAI.Configure(o =>
        {
            o.Analytics = Recorder;
            o.EmitLlmCalls = true;
            configure?.Invoke(o);
        });
    }

    internal MockLlmHandler Llm { get; } = new();

    internal Recorder Recorder { get; }

    internal OpenAIClientOptions Options(RudderStackOpenAIOptions? tracking = null, bool twice = false, TimeSpan? timeout = null, ClientRetryPolicy? retry = null) =>
        OpenAICallOps.Options(Llm, tracking, twice, timeout, retry);

    internal ChatClient Chat(OpenAIClientOptions? options = null) => new("gpt-4.1-mini", new ApiKeyCredential("k"), options ?? Options());

    internal void Script(string route, params JsonElement[] replies) => Llm.Script(route, replies);

    internal async Task<List<JsonObject>> EventsAsync(string name)
    {
        await RudderStackAI.FlushAsync();
        return Recorder.Named(name);
    }

    internal async Task<JsonObject> ResponseAsync()
    {
        await RudderStackAI.FlushAsync();
        return Recorder.Response();
    }

    public void Dispose()
    {
        Llm.Dispose();
        RudderStackAI.ResetForTests();
    }
}

internal static class Captured
{
    internal static List<JsonObject> Named(this Recorder recorder, string name) =>
        [.. recorder.Tracks.Where(t => (string?)t["event"] == name).Select(t => t["properties"]!.AsObject())];

    internal static JsonObject Response(this Recorder recorder) => Assert.Single(recorder.Named("ai_response_received"));
}

// Wire payloads of the mock LLM (FIXTURE-FORMAT.md, replies).
internal static class Wire
{
    internal const string Request = """{"model":"gpt-4.1-mini","messages":[{"role":"user","content":"Where is my refund?"}]}""";

    internal const string StreamRequest = """{"model":"gpt-4.1-mini","messages":[{"role":"user","content":"Where is my refund?"}],"stream":true}""";

    internal static JsonElement J(string json) => JsonDocument.Parse(json).RootElement.Clone();

    internal static string ChatBody(string content = "hello", string extra = "") =>
        $$$"""{"id":"chatcmpl-1","object":"chat.completion","model":"gpt-4.1-mini","choices":[{"index":0,"message":{"role":"assistant","content":"{{{content}}}"},"finish_reason":"stop"}],"usage":{"prompt_tokens":10,"completion_tokens":5}{{{extra}}}}""";

    internal static JsonElement Reply(string body, int status = 200, string? headers = null) =>
        J($$$"""{"status":{{{status}}},"json":{{{body}}}{{{(headers is null ? "" : ",\"headers\":" + headers)}}}}""");

    internal static JsonElement Error(int status, string message, string? code = null, string? param = null) =>
        Reply($$$"""{"error":{"message":"{{{message}}}","type":"invalid_request_error","param":{{{(param is null ? "null" : "\"" + param + "\"")}}},"code":{{{(code is null ? "null" : "\"" + code + "\"")}}}}}""", status);

    internal static JsonElement Sse(IEnumerable<string> data, bool hangAfter = false) =>
        J("{\"sse\":[" + string.Join(",", data.Select(d => d == "[DONE]" ? "{\"data\":\"[DONE]\"}" : "{\"data\":" + d + "}")) + "]" + (hangAfter ? ",\"hang_after\":true" : "") + "}");

    internal static string Chunk(string content, string? finish = null) =>
        $$$"""{"id":"chatcmpl-1","model":"gpt-4.1-mini","choices":[{"index":0,"delta":{"content":"{{{content}}}"},"finish_reason":{{{(finish is null ? "null" : "\"" + finish + "\"")}}}}]}""";

    internal const string UsageChunk = """{"id":"chatcmpl-1","model":"gpt-4.1-mini","choices":[],"usage":{"prompt_tokens":10,"completion_tokens":5}}""";

    internal static JsonElement ChatStream(bool hangAfter = false) =>
        Sse([Chunk("Hel"), Chunk("lo"), Chunk("", "stop"), UsageChunk, "[DONE]"], hangAfter);

    internal static async Task<List<StreamingChatCompletionUpdate>> ReadAsync(AsyncCollectionResult<StreamingChatCompletionUpdate> stream)
    {
        var updates = new List<StreamingChatCompletionUpdate>();
        await foreach (var update in stream) updates.Add(update);
        return updates;
    }

    internal static BinaryContent Body(string json) => BinaryContent.Create(BinaryData.FromString(json));
}
