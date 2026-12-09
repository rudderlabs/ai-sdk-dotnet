using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace RudderStack.AI.OpenAI;

// The request as GenAI input messages ({ role, parts }), the same parts every SDK builds (Node openai/index.ts).
internal static partial class InputMessages
{
    // Chat Completions `messages` (`developer` is `system`).
    internal static JsonArray Chat(JsonElement request)
    {
        var list = new JsonArray();
        foreach (var m in request.P("messages").Items())
        {
            if (!m.IsObject()) continue;
            var role = m.P("role").Str();
            if (role is "tool" or "function")
            {
                Add(list, "tool", [ToolResponse(m.P("tool_call_id").Str() ?? m.P("name").Str(), TextOrParts(m.P("content")))]);
                continue;
            }
            var parts = Parts(m.P("content"));
            foreach (var t in m.P("tool_calls").Items())
            {
                var function = t.P("function");
                var custom = t.P("custom");
                AddCall(parts, t.P("id").Str(), function.P("name").Str() ?? custom.P("name").Str(), function.P("arguments") is { ValueKind: not JsonValueKind.Undefined } a ? a : custom.P("input"));
            }
            var legacy = m.P("function_call");
            if (legacy.IsObject()) AddCall(parts, null, legacy.P("name").Str(), legacy.P("arguments"));
            Add(list, role == "developer" ? "system" : role ?? "", parts);
        }
        return list;
    }

    // Responses `instructions` and `input`.
    internal static JsonArray Responses(JsonElement request)
    {
        var list = new JsonArray();
        if (request.P("instructions").Str() is { } instructions) Add(list, "system", Text(instructions));
        var input = request.P("input");
        if (input.Str() is { } prompt) Add(list, "user", Text(prompt));
        foreach (var item in input.Items())
        {
            if (!item.IsObject()) continue;
            var type = item.P("type").Str() ?? "message";
            if (type is "function_call" or "custom_tool_call")
            {
                var parts = new JsonArray();
                AddCall(parts, item.P("call_id").Str() ?? item.P("id").Str(), item.P("name").Str(), item.P("arguments") is { ValueKind: not JsonValueKind.Undefined } a ? a : item.P("input"));
                Add(list, "assistant", parts);
            }
            else if (type.EndsWith("_call_output", StringComparison.Ordinal))
            {
                Add(list, "tool", [ToolResponse(item.P("call_id").Str(), TextOrParts(item.P("output")))]);
            }
            else if (type == "message")
            {
                var role = item.P("role").Str();
                Add(list, role == "developer" ? "system" : role ?? "", Parts(item.P("content")));
            }
            else
            {
                Add(list, "assistant", Other(type));
            }
        }
        return list;
    }

    // The tool calls a response asked for, as output_tool_calls.
    internal static JsonObject OutputCall(string? id, string name, object? arguments)
    {
        var call = new JsonObject { ["name"] = name };
        // After name, before arguments: the order the capture budget counts them in.
        if (id is { Length: > 0 }) call["id"] = id;
        if (arguments is not null) call["arguments"] = arguments is JsonElement e ? Json.Node(e) : JsonValue.Create(arguments.ToString());
        return call;
    }

    private static void Add(JsonArray list, string role, JsonArray parts)
    {
        if (parts.Count > 0) list.Add(new JsonObject { ["role"] = role, ["parts"] = parts });
    }

    private static JsonArray Text(string? text) => text is { Length: > 0 } ? [new JsonObject { ["type"] = "text", ["content"] = text }] : [];

    private static JsonArray Other(string? type) => type is { Length: > 0 } ? [new JsonObject { ["type"] = type }] : [];

    private static void AddCall(JsonArray parts, string? id, string? name, JsonElement arguments)
    {
        if (name is not { Length: > 0 }) return;
        var part = new JsonObject { ["type"] = "tool_call" };
        if (id is { Length: > 0 }) part["id"] = id;
        part["name"] = name;
        if (Json.ToolValue(arguments) is { } value) part["arguments"] = value is JsonElement e ? Json.Node(e) : JsonValue.Create(value.ToString());
        parts.Add(part);
    }

    private static JsonObject ToolResponse(string? id, JsonNode? response)
    {
        var part = new JsonObject { ["type"] = "tool_call_response" };
        if (id is { Length: > 0 }) part["id"] = id;
        if (response is not null) part["response"] = response;
        return part;
    }

    // A tool result's content: text as a string, anything else as its parts.
    private static JsonNode? TextOrParts(JsonElement content)
    {
        if (content.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null) return null;
        if (content.ValueKind == JsonValueKind.String) return JsonValue.Create(content.GetString());
        var parts = Parts(content);
        return parts.All(p => p?["type"]?.GetValue<string>() == "text")
            ? JsonValue.Create(string.Concat(parts.Select(p => p!["content"]!.GetValue<string>())))
            : parts;
    }

    private static JsonArray Parts(JsonElement content)
    {
        if (content.ValueKind == JsonValueKind.String) return Text(content.GetString());
        var parts = new JsonArray();
        foreach (var c in content.Items())
        {
            var type = c.P("type").Str();
            switch (type)
            {
                case "text" or "input_text" or "output_text":
                    Append(parts, Text(c.P("text").Str()));
                    break;
                case "refusal":
                    Append(parts, Text(c.P("refusal").Str()));
                    break;
                case "image_url":
                    Append(parts, Uri("image", c.P("image_url").P("url").Str()));
                    break;
                case "input_image":
                    Append(parts, c.P("file_id").Str() is { Length: > 0 } fileId ? [FileRef("image", fileId)] : Uri("image", c.P("image_url").Str()));
                    break;
                case "input_audio":
                    parts.Add(Blob("audio", AudioMime(c.P("input_audio").P("format").Str())));
                    break;
                case "file" or "input_file":
                    Append(parts, FilePart(c, type));
                    break;
                default:
                    Append(parts, Other(type));
                    break;
            }
        }
        return parts;
    }

    private static void Append(JsonArray target, JsonArray source)
    {
        foreach (var part in source.ToList())
        {
            source.Remove(part);
            target.Add(part);
        }
    }

    // A file input: by file_id, URL, or inline file_data (kind only).
    private static JsonArray FilePart(JsonElement part, string type)
    {
        var file = part.P("file").IsObject() ? part.P("file") : part;
        if (file.P("file_id").Str() is { Length: > 0 } id) return [FileRef("document", id)];
        if (file.P("file_url").Str() is { } url) return Uri("document", url);
        return file.P("file_data").Str() is { } data
            ? DataUri().IsMatch(data) ? Uri("document", data) : [Blob("document", null)]
            : Other(type);
    }

    private static JsonArray Uri(string modality, string? uri)
    {
        if (uri is not { Length: > 0 }) return [];
        if (!DataUri().IsMatch(uri)) return [new JsonObject { ["type"] = "uri", ["modality"] = modality, ["uri"] = uri }];
        var mime = DataMime().Match(uri) is { Success: true } m && m.Groups[1].Value.Length > 0 ? m.Groups[1].Value : null;
        return [Blob(modality, mime)];
    }

    private static JsonObject Blob(string modality, string? mime)
    {
        var part = new JsonObject { ["type"] = "blob", ["modality"] = modality };
        if (mime is { Length: > 0 }) part["mime_type"] = mime;
        return part;
    }

    private static JsonObject FileRef(string modality, string id) => new() { ["type"] = "file", ["modality"] = modality, ["file_id"] = id };

    private static string? AudioMime(string? format) =>
        format is { Length: > 0 } ? "audio/" + (format.Equals("mp3", StringComparison.OrdinalIgnoreCase) ? "mpeg" : format.ToLowerInvariant()) : null;

    [GeneratedRegex(@"^data:", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex DataUri();

    [GeneratedRegex(@"^data:([^;,]*)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex DataMime();
}
