using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.AI;

namespace RudderStack.AI.Extensions.AI;

/// <summary>What the middleware reads from Microsoft.Extensions.AI requests and responses.</summary>
internal static class ChatMapping
{
    /// <summary>
    /// The name of the one function the request forces: <c>ChatToolMode.RequireSpecific(name)</c>, or <c>RequireAny</c>
    /// with a single tool. Its calls may be structured output rather than tool use.
    /// </summary>
    internal static string? ForcedToolName(ChatOptions? options)
    {
        if (options?.ToolMode is not RequiredChatToolMode required) return null;
        if (!string.IsNullOrEmpty(required.RequiredFunctionName)) return required.RequiredFunctionName;
        return options.Tools is [{ } only] && only is AIFunctionDeclaration ? only.Name : null;
    }

    /// <summary>The arguments of a tool call as a JSON object, the form tool event rules read; null when it has none.</summary>
    internal static JsonElement? ArgumentsOf(FunctionCallContent call) =>
        Node(call.Arguments) is { } node ? JsonSerializer.SerializeToElement(node) : null;

    /// <summary>The GenAI <c>{ role, parts }</c> messages of a request; messages with no part are left out.</summary>
    internal static JsonArray Messages(IEnumerable<ChatMessage> messages)
    {
        var result = new JsonArray();
        foreach (var message in messages)
        {
            var parts = new JsonArray();
            foreach (var content in message.Contents)
            {
                if (Part(content) is { } part) parts.Add(part);
            }
            if (parts.Count > 0) result.Add(new JsonObject { ["role"] = message.Role.Value, ["parts"] = parts });
        }
        return result;
    }

    /// <summary>The <c>{ name, id, arguments }</c> list of the tool calls a response asks for.</summary>
    internal static JsonArray? ToolCalls(IReadOnlyList<FunctionCallContent> calls) => calls.Count == 0
        ? null
        : new JsonArray([.. calls.Select(OutputCall)]);

    // The id after name, before arguments: the order the capture budget counts them in.
    private static JsonNode OutputCall(FunctionCallContent c)
    {
        var call = new JsonObject { ["name"] = c.Name };
        if (!string.IsNullOrEmpty(c.CallId)) call["id"] = c.CallId;
        call["arguments"] = Captured(c.Arguments);
        return call;
    }

    private static JsonObject? Part(AIContent content) => content switch
    {
        TextContent { Text: { Length: > 0 } text } => new JsonObject { ["type"] = "text", ["content"] = text },
        TextReasoningContent { Text: { Length: > 0 } text } => new JsonObject { ["type"] = "reasoning", ["content"] = text },
        FunctionCallContent call => new JsonObject { ["type"] = "tool_call", ["id"] = call.CallId, ["name"] = call.Name, ["arguments"] = Captured(call.Arguments) },
        FunctionResultContent result => new JsonObject { ["type"] = "tool_call_response", ["id"] = result.CallId, ["response"] = Captured(result.Result) },
        UriContent uri => new JsonObject { ["type"] = "uri", ["modality"] = Modality(uri.MediaType), ["uri"] = uri.Uri.ToString() },
        HostedFileContent file => new JsonObject { ["type"] = "file", ["modality"] = Modality(file.MediaType), ["file_id"] = file.FileId },
        DataContent data => new JsonObject { ["type"] = "blob", ["modality"] = Modality(data.MediaType), ["mime_type"] = data.MediaType },
        _ => null,
    };

    private static string Modality(string? mediaType) => mediaType switch
    {
        _ when mediaType?.StartsWith("image/", StringComparison.OrdinalIgnoreCase) == true => "image",
        _ when mediaType?.StartsWith("audio/", StringComparison.OrdinalIgnoreCase) == true => "audio",
        _ when mediaType?.StartsWith("video/", StringComparison.OrdinalIgnoreCase) == true => "video",
        _ => "document",
    };

    // Request content is captured: inline binary (byte arrays, data: URIs) is removed before the value becomes JSON text.
    /// <summary>A tool result as the interaction records it: a framework failure, or a <c>successful: false</c> output, is an error.</summary>
    internal static ToolResult ResultOf(FunctionResultContent result)
    {
        var failed = result.Exception is null && ErrorClassifier.ToolOutputFailed(result.Result);
        return new ToolResult
        {
            Id = result.CallId,
            Result = result.Result,
            Error = result.Exception is not null || failed ? true : null,
            ErrorType = failed ? "api_error" : null,
            OutputFailure = failed,
        };
    }

    private static JsonNode? Captured(object? value) => ValueCapture.Capture(value, new CaptureBudget());

    private static JsonNode? Node(object? value)
    {
        try
        {
            return value switch
            {
                null => null,
                JsonElement element => JsonSerializer.SerializeToNode(element),
                _ => JsonSerializer.SerializeToNode(value, value.GetType(), AIJsonUtilities.DefaultOptions),
            };
        }
        catch (Exception ex) when (ex is NotSupportedException or JsonException or InvalidOperationException)
        {
            // Not serialisable (a cycle, a stream): the part keeps its type and name only.
            return null;
        }
    }
}
