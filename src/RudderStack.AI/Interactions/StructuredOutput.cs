using System.Text.Json;

namespace RudderStack.AI;

/// <summary>
/// Structured output through a forced tool (Node <c>structured-output.ts</c>): the tool a request forces, whatever the
/// provider or library, so its call can be left out of the tool counts when it never ran.
/// </summary>
internal static class StructuredOutput
{
    /// <summary>
    /// The name of the one tool <paramref name="request"/> forces: OpenAI <c>tool_choice</c> (<c>function</c>), Anthropic
    /// (<c>tool</c>), Bedrock <c>toolConfig.toolChoice.tool</c>, or Gemini <c>functionCallingConfig</c> in <c>ANY</c> mode
    /// with exactly one allowed name; otherwise null.
    /// </summary>
    internal static string? ForcedToolName(JsonElement request)
    {
        var choice = Object(Get(request, "tool_choice") ?? Get(request, "toolChoice"));
        var type = Text(Get(choice, "type"));
        if (type == "function") return Name(Get(Object(Get(choice, "function")), "name") ?? Get(choice, "name"));
        if (type == "tool") return Name(Get(choice, "name") ?? Get(choice, "toolName"));
        var config = Object(Get(request, "toolConfig") ?? Get(Object(Get(request, "config")), "toolConfig"));
        if (Name(Get(Object(Get(Object(Get(config, "toolChoice")), "tool")), "name")) is { } bedrock) return bedrock;
        var gemini = Object(Get(config, "functionCallingConfig"));
        return Text(Get(gemini, "mode")) == "ANY" && Get(gemini, "allowedFunctionNames") is { ValueKind: JsonValueKind.Array } allowed &&
            allowed.GetArrayLength() == 1
            ? Name(allowed[0])
            : null;
    }

    private static JsonElement? Get(JsonElement? o, string key) =>
        o is { ValueKind: JsonValueKind.Object } e && e.TryGetProperty(key, out var v) && v.ValueKind != JsonValueKind.Null ? v : null;

    private static JsonElement? Object(JsonElement? value) => value is { ValueKind: JsonValueKind.Object } ? value : null;

    private static string? Text(JsonElement? value) => value is { ValueKind: JsonValueKind.String } e ? e.GetString() : null;

    private static string? Name(JsonElement? value) => Text(value) is { Length: > 0 } name ? name : null;
}
