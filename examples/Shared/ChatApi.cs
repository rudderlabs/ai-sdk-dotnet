using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;

namespace RudderStack.AI.Examples;

/// <summary>One Chat Completions answer.</summary>
public sealed record ChatResult(JsonObject Body, DateTimeOffset StartedAt, DateTimeOffset EndedAt, string RequestedModel)
{
    /// <summary>The assistant message.</summary>
    public JsonObject Message => Body["choices"]![0]!["message"]!.AsObject();

    /// <summary>The answer text, or empty.</summary>
    public string Text => Message["content"]?.GetValue<string>() ?? "";

    /// <summary>The tool calls the model asked for.</summary>
    public IReadOnlyList<JsonObject> ToolCalls => [.. (Message["tool_calls"] as JsonArray ?? []).Select(c => c!.AsObject())];

    /// <summary>The model call as <see cref="Interaction.RecordCall"/> takes it.</summary>
    public LlmCall ToLlmCall(string provider = "openai")
    {
        var usage = Body["usage"]!;
        return new LlmCall
        {
            Provider = provider,
            Model = Body["model"]!.GetValue<string>(),
            RequestedModel = RequestedModel,
            InputTokens = usage["prompt_tokens"]!.GetValue<long>(),
            OutputTokens = usage["completion_tokens"]!.GetValue<long>(),
            CachedInputTokens = usage["prompt_tokens_details"]?["cached_tokens"]?.GetValue<long>() ?? 0,
            ReasoningTokens = usage["completion_tokens_details"]?["reasoning_tokens"]?.GetValue<long>(),
            ResponseId = Body["id"]?.GetValue<string>(),
            FinishReason = Body["choices"]![0]!["finish_reason"]?.GetValue<string>(),
            StartedAt = StartedAt,
            EndedAt = EndedAt,
        };
    }
}

/// <summary>A plain-HttpClient OpenAI Chat Completions caller: what a team does for a client the SDK has no wrapper for.</summary>
public sealed class ChatApi(HttpClient http, string baseUrl, string model, string apiKey)
{
    /// <summary>The requested model.</summary>
    public string Model => model;

    /// <summary>Posts one chat request; a failed status throws <see cref="HttpRequestException"/> carrying it.</summary>
    public async Task<ChatResult> CompleteAsync(JsonArray messages, JsonArray? tools = null, CancellationToken ct = default)
    {
        var body = new JsonObject { ["model"] = model, ["messages"] = messages.DeepClone() };
        if (tools is not null) body["tools"] = tools.DeepClone();
        using var request = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl}/chat/completions")
        {
            Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json"),
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
        var startedAt = DateTimeOffset.UtcNow;
        using var response = await http.SendAsync(request, ct).ConfigureAwait(false);
        var text = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            throw new HttpRequestException($"HTTP {(int)response.StatusCode}", null, response.StatusCode);
        }
        return new ChatResult(JsonNode.Parse(text)!.AsObject(), startedAt, DateTimeOffset.UtcNow, model);
    }

    /// <summary>A user or system message.</summary>
    public static JsonObject Message(string role, string content) => new() { ["role"] = role, ["content"] = content };
}

/// <summary>Fixed Chat Completions replies for <c>--check</c>.</summary>
public static class Replies
{
    /// <summary>A text answer with usage.</summary>
    public static JsonObject Text(string id, string text, int promptTokens, int completionTokens, int cached = 0, string model = "gpt-4.1-mini-2025-04-14") =>
        Reply(id, model, new JsonObject { ["role"] = "assistant", ["content"] = text }, "stop", promptTokens, completionTokens, cached);

    /// <summary>An answer that calls <paramref name="tool"/> once.</summary>
    public static JsonObject ToolCall(string id, string callId, string tool, string arguments, int promptTokens, int completionTokens) =>
        Reply(id, "gpt-4.1-mini-2025-04-14", new JsonObject
        {
            ["role"] = "assistant",
            ["content"] = null,
            ["tool_calls"] = new JsonArray(new JsonObject
            {
                ["id"] = callId,
                ["type"] = "function",
                ["function"] = new JsonObject { ["name"] = tool, ["arguments"] = arguments },
            }),
        }, "tool_calls", promptTokens, completionTokens, 0);

    private static JsonObject Reply(string id, string model, JsonObject message, string finish, int prompt, int completion, int cached) => new()
    {
        ["id"] = id,
        ["object"] = "chat.completion",
        ["model"] = model,
        ["choices"] = new JsonArray(new JsonObject { ["index"] = 0, ["message"] = message, ["finish_reason"] = finish }),
        ["usage"] = new JsonObject
        {
            ["prompt_tokens"] = prompt,
            ["completion_tokens"] = completion,
            ["total_tokens"] = prompt + completion,
            ["prompt_tokens_details"] = new JsonObject { ["cached_tokens"] = cached },
        },
    };
}
