using System.ClientModel.Primitives;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace RudderStack.AI.OpenAI;

// What a LiteLLM proxy reports in its response headers: its cost, and the deployment that served the call (the body's
// model is the alias the app asked for).
internal readonly record struct Gateway(double? Cost, string? Model)
{
    internal static Gateway Of(PipelineResponse? response)
    {
        if (response is null) return default;
        response.Headers.TryGetValue("x-litellm-response-cost", out var cost);
        response.Headers.TryGetValue("x-litellm-model-name", out var model);
        return new Gateway(CostCalculator.ReportedCost(cost), model is { } m && m.Trim() is { Length: > 0 } t ? t : null);
    }
}

internal static class OpenAIErrors
{
    // A failed response or stream event: the status, else a rate-limit or context code, else api_error.
    internal static string TypeOf(int? status, string? code, string? message)
    {
        var type = ErrorClassifier.Classify(null, status, code, message).ErrorType;
        return type == "app_error" ? "api_error" : type;
    }

    // A provider error body ({ error: { code, message } }, or the error flat).
    internal static string TypeOfBody(int? status, JsonElement body)
    {
        var error = body.P("error").IsObject() ? body.P("error") : body;
        return TypeOf(status, error.P("code").Str(), error.P("message").Str());
    }

    // A streamed error event (a chunk with a top-level error), like the client's own APIError.
    internal static string TypeOfStreamError(JsonElement data) =>
        TypeOfBody(null, data.P("error").P("error").IsObject() ? data.P("error") : data);
}

// A response read as the LlmCall it reports and the tool calls it made (Node openai/index.ts onResponse, Go onChatResponse/recordResponse).
internal static class OpenAIExtract
{
    private static readonly Dictionary<string, string> ServerTools = new(StringComparer.Ordinal)
    {
        ["web_search_call"] = "web_search",
        ["file_search_call"] = "file_search",
        ["code_interpreter_call"] = "code_interpreter",
        ["image_generation_call"] = "image_generation",
    };

    internal static string? ChatToolName(JsonElement tool) => tool.P("function").P("name").Str() ?? tool.P("custom").P("name").Str();

    internal static ToolCall ChatTool(JsonElement tool)
    {
        var arguments = tool.P("function").P("arguments");
        return new ToolCall
        {
            Id = tool.P("id").Str(),
            Name = ChatToolName(tool),
            Arguments = Json.ToolValue(arguments.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null ? tool.P("custom").P("input") : arguments),
        };
    }

    // Every tool the model invoked is an output item named *_call: function and custom tools plus built-in ones.
    internal static bool IsToolCall(JsonElement item) => item.P("type").Str()?.EndsWith("_call", StringComparison.Ordinal) == true;

    internal static ToolCall ItemTool(JsonElement item)
    {
        var type = item.P("type").Str() ?? "";
        var text = item.P("arguments").NonEmpty() ?? item.P("input").NonEmpty();
        return new ToolCall
        {
            Id = item.P("call_id").Str() ?? item.P("id").Str(),
            // Built-in tools have no name: web_search_call is the web_search tool.
            Name = item.P("name").Str() ?? type[..^"_call".Length],
            McpServer = type == "mcp_call" ? item.P("server_label").NonEmpty() ?? item.P("server_name").NonEmpty() ?? item.P("server").NonEmpty() : null,
            Arguments = Json.ParseText(text),
        };
    }

    internal static JsonArray? OutputCalls(IEnumerable<ToolCall> tools, bool wanted)
    {
        if (!wanted) return null;
        var calls = new JsonArray();
        foreach (var t in tools)
        {
            if (t.Name is { Length: > 0 } name) calls.Add(InputMessages.OutputCall(t.Id, name, t.Arguments));
        }
        return calls;
    }

    internal static bool RecordChat(TrackedCall c, JsonElement body, Gateway gateway)
    {
        var usage = body.P("usage");
        var choices = body.P("choices");
        var first = choices.Items().FirstOrDefault();
        var message = first.P("message");
        // A refusal (structured outputs) finishes with stop on the wire; name it as Anthropic does.
        var finish = message.P("refusal").NonEmpty() is not null ? "refusal" : first.P("finish_reason").NonEmpty();
        // Every returned choice was generated: count the tool calls of all of them.
        var tools = choices.Items().SelectMany(ch => ch.P("message").P("tool_calls").Items()).Where(t => t.IsObject()).Select(ChatTool).ToList();
        var recorded = c.Record(new LlmCall
        {
            Model = gateway.Model ?? body.P("model").NonEmpty() ?? c.Model,
            RequestedModel = c.Model,
            // prompt_tokens includes the cached tokens.
            InputTokens = usage.P("prompt_tokens").Count(),
            OutputTokens = usage.P("completion_tokens").Count(),
            ReasoningTokens = usage.P("completion_tokens_details").P("reasoning_tokens").CountOrNull(),
            CachedInputTokens = usage.P("prompt_tokens_details").P("cached_tokens").Count(),
            CostUsd = CostCalculator.ReportedCost(usage.P("cost")) ?? gateway.Cost,
            ServiceTier = body.P("service_tier").Str(),
            ResponseId = body.P("id").Str(),
            FinishReason = finish,
            UsageUnknown = !usage.IsObject(),
            OutputText = message.P("content").Str(),
            OutputToolCalls = OutputCalls(tools, c.WantsContent),
        });
        if (recorded) c.RecordTools(tools);
        return true;
    }

    // False for a background response that is only queued: its outcome comes from polling, which is not tracked.
    internal static bool RecordResponses(TrackedCall c, JsonElement response, Gateway gateway, string? streamedText = null)
    {
        var status = response.P("status").Str();
        if (status is "queued" or "in_progress") return false;
        var usage = response.P("usage");
        var tools = new List<ToolCall>();
        var counts = new Dictionary<string, int>(StringComparer.Ordinal);
        var texts = new List<string>();
        var messages = 0;
        var refusal = false;
        foreach (var item in response.P("output").Items())
        {
            var type = item.P("type").Str();
            if (IsToolCall(item)) tools.Add(ItemTool(item));
            if (type is not null && ServerTools.TryGetValue(type, out var kind)) counts[kind] = counts.GetValueOrDefault(kind) + 1;
            if (type != "message") continue;
            messages++;
            foreach (var part in item.P("content").Items())
            {
                var partType = part.P("type").Str();
                refusal |= partType == "refusal";
                if (partType == "output_text" && part.P("text").Str() is { Length: > 0 } text) texts.Add(text);
            }
        }
        // A failed response arrives as a normal object, not an error: keep its usage, record the error.
        var errorType = status switch
        {
            "failed" => OpenAIErrors.TypeOf(null, response.P("error").P("code").Str(), null),
            "cancelled" => "cancelled",
            _ => null,
        };
        string? finish;
        if (status == "completed")
        {
            // Only tool calls: the model handed over to the app, as Chat Completions' tool_calls says.
            finish = refusal ? "refusal" : tools.Count > 0 && messages == 0 ? "tool_calls" : "stop";
        }
        else
        {
            var reason = response.P("incomplete_details").P("reason").NonEmpty();
            finish = reason == "max_output_tokens" ? "length" : reason ?? status;
        }
        var recorded = c.Record(new LlmCall
        {
            Model = gateway.Model ?? response.P("model").NonEmpty() ?? c.Model,
            RequestedModel = c.Model,
            // input_tokens includes the cached tokens.
            InputTokens = usage.P("input_tokens").Count(),
            OutputTokens = usage.P("output_tokens").Count(),
            ReasoningTokens = usage.P("output_tokens_details").P("reasoning_tokens").CountOrNull(),
            CachedInputTokens = usage.P("input_tokens_details").P("cached_tokens").Count(),
            CostUsd = errorType == "cancelled" ? null : CostCalculator.ReportedCost(usage.P("cost")) ?? gateway.Cost,
            ServiceTier = response.P("service_tier").Str(),
            ServerToolCalls = counts.Count > 0 ? counts : null,
            ResponseId = response.P("id").Str(),
            FinishReason = finish,
            ErrorType = errorType,
            UsageUnknown = !usage.IsObject(),
            OutputText = streamedText ?? (texts.Count > 0 ? string.Concat(texts) : response.P("output_text").Str()),
            OutputToolCalls = OutputCalls(tools, c.WantsContent),
        });
        if (recorded) c.RecordTools(tools);
        return true;
    }
}
