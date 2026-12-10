using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace RudderStack.AI;

/// <summary>
/// One model call's captured content, before masking: <c>input_messages</c> (GenAI <c>{ role, parts }</c> shape),
/// <c>input_truncated</c>, <c>output_text</c> and <c>output_tool_calls</c>. Null fields are left out of the event.
/// </summary>
internal sealed record CallContentFields(JsonArray? InputMessages, bool InputTruncated, string? OutputText, JsonArray? OutputToolCalls);

/// <summary>
/// Captures a call's content. The caller checks the capture policy first, so with content capture off no app value is
/// read. Each field is its own captured value with its own budget: messages past it lose the newest ones.
/// </summary>
internal static class CallContent
{
    /// <summary>Code points kept per string, so masking never withholds a long message.</summary>
    internal const int MaxCodePoints = 32_000;

    // Tool-call arguments sit below the field and the call, as in Node.js, so they keep MaxDepth - 2 levels.
    private const int ArgumentsDepth = 2;

    private static readonly object Skipped = new();

    /// <summary>The content, or null when no field has any; a field that cannot be built is left out alone.</summary>
    internal static CallContentFields? Capture(object? inputMessages, string? outputText, object? outputToolCalls, CaptureReport? report = null)
    {
        report ??= new CaptureReport();
        var messages = Messages(ValueCapture.Capture(inputMessages, new CaptureBudget(), report), out var truncated);
        var text = string.IsNullOrEmpty(outputText) ? null : Cut(outputText, MaxCodePoints, out _);
        var calls = ToolCalls(outputToolCalls, report);
        return messages is null && text is null && calls is null ? null : new CallContentFields(messages, truncated, text, calls);
    }

    // Messages as { role, parts: [{ type, ... }] }; anything else is skipped. Parts carry no inline bytes.
    private static JsonArray? Messages(JsonNode? captured, out bool truncated)
    {
        truncated = false;
        if (captured is not JsonArray messages) return null;
        for (var i = messages.Count - 1; i >= 0; i--)
        {
            if (messages[i] is not JsonObject m || AsString(m["role"]) is null || m["parts"] is not JsonArray parts)
            {
                messages.RemoveAt(i);
                continue;
            }
            for (var j = parts.Count - 1; j >= 0; j--)
            {
                if (parts[j] is JsonObject part && AsString(part["type"]) is not null) InlineFree(part);
                else parts.RemoveAt(j);
            }
        }
        if (messages.Count == 0) return null;
        truncated = CapStrings(messages);
        return messages;
    }

    // A blob loses its content; a data: URI part becomes a blob with its mime_type, else the URI's media type;
    // any other URI loses its query string and fragment.
    private static void InlineFree(JsonObject part)
    {
        var type = AsString(part["type"]);
        if (type == "blob")
        {
            part.Remove("content");
            return;
        }
        if (type != "uri" || AsString(part["uri"]) is not { } uri) return;
        if (!uri.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
        {
            part["uri"] = SpanContentKeys.WithoutQuery(uri);
            return;
        }
        part.Remove("uri");
        part["type"] = "blob";
        if (!string.IsNullOrEmpty(AsString(part["mime_type"]))) return;
        part.Remove("mime_type");
        var end = uri.AsSpan(5).IndexOfAny(';', ',');
        var mime = end < 0 ? uri[5..] : uri.Substring(5, end);
        if (mime.Length > 0) part["mime_type"] = mime;
    }

    // { id?, name, arguments? } for each call with a name; JSON text arguments are parsed. One budget for the field.
    private static JsonArray? ToolCalls(object? field, CaptureReport report)
    {
        var budget = new CaptureBudget();
        if (ValueCapture.Capture(field, budget, report) is not JsonArray captured) return null;
        var calls = new JsonArray();
        foreach (var item in captured)
        {
            if (item is not JsonObject t || AsString(t["name"]) is not { Length: > 0 } name) continue;
            var call = new JsonObject();
            if (AsString(t["id"]) is { Length: > 0 } id) call["id"] = id;
            call["name"] = name;
            if (t.TryGetPropertyValue("arguments", out var arguments))
            {
                // JSON text is sent parsed ("null" as null), cut to the levels arguments keep; other text as is.
                if (AsString(arguments) is not { } text || !TryParseJson(text, out var parsed)) call["arguments"] = arguments?.DeepClone();
                else if (ValueCapture.TryCapture(parsed, budget, out var node, report, ArgumentsDepth)) call["arguments"] = node;
            }
            calls.Add(call);
        }
        if (calls.Count == 0) return null;
        CapStrings(calls);
        return calls;
    }

    /// <summary>
    /// JSON text read as <c>JSON.parse</c> reads it, into plain values; false when it is not one JSON value. Any depth
    /// parses (a reader stays linear in depth, unlike <see cref="JsonDocument"/>); containers past
    /// <see cref="ValueCapture.MaxDepth"/> levels are skipped, as a capture leaves them out anyway.
    /// </summary>
    internal static bool TryParseJson(string text, out object? value)
    {
        value = null;
        try
        {
            var reader = new Utf8JsonReader(Encoding.UTF8.GetBytes(text), new JsonReaderOptions { MaxDepth = int.MaxValue });
            if (!reader.Read()) return false;
            value = Read(ref reader);
            return !reader.Read();
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            // Not JSON, or a string no .NET string can hold (a lone surrogate escape): the text is then sent as it is.
            value = null;
            return false;
        }
    }

    private static object? Read(ref Utf8JsonReader reader)
    {
        switch (reader.TokenType)
        {
            case JsonTokenType.StartArray or JsonTokenType.StartObject when reader.CurrentDepth >= ValueCapture.MaxDepth:
                reader.Skip();
                return Skipped;
            case JsonTokenType.StartArray:
                var list = new List<object?>();
                while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
                {
                    if (Read(ref reader) is var item && !ReferenceEquals(item, Skipped)) list.Add(item);
                }
                return list;
            case JsonTokenType.StartObject:
                // A repeated key keeps its first place and its last value, as in JavaScript.
                var map = new Dictionary<string, object?>(StringComparer.Ordinal);
                while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
                {
                    var key = reader.GetString()!;
                    reader.Read();
                    if (Read(ref reader) is var item && !ReferenceEquals(item, Skipped)) map[key] = item;
                }
                return map;
            case JsonTokenType.String:
                return reader.GetString();
            case JsonTokenType.Number:
                if (reader.TryGetInt64(out var l)) return l;
                if (reader.TryGetUInt64(out var u)) return u;
                return reader.TryGetDouble(out var d) ? d : null;
            case JsonTokenType.True:
                return true;
            case JsonTokenType.False:
                return false;
            default:
                return null;
        }
    }

    // Shortens every string past MaxCodePoints; true when one was cut.
    private static bool CapStrings(JsonNode? node)
    {
        var cut = false;
        switch (node)
        {
            case JsonObject o:
                foreach (var key in o.Select(p => p.Key).ToList())
                {
                    if (AsString(o[key]) is { } s)
                    {
                        o[key] = Cut(s, MaxCodePoints, out var hit);
                        cut |= hit;
                    }
                    else
                    {
                        cut |= CapStrings(o[key]);
                    }
                }
                break;
            case JsonArray a:
                for (var i = 0; i < a.Count; i++)
                {
                    if (AsString(a[i]) is { } s)
                    {
                        a[i] = Cut(s, MaxCodePoints, out var hit);
                        cut |= hit;
                    }
                    else
                    {
                        cut |= CapStrings(a[i]);
                    }
                }
                break;
        }
        return cut;
    }

    // At most max code points (a surrogate pair is one; a lone surrogate counts alone).
    private static string Cut(string text, int max, out bool cut)
    {
        cut = false;
        if (text.Length <= max) return text;
        var points = 0;
        for (var i = 0; i < text.Length; i++)
        {
            if (points == max)
            {
                cut = true;
                return text[..i];
            }
            if (char.IsHighSurrogate(text[i]) && i + 1 < text.Length && char.IsLowSurrogate(text[i + 1])) i++;
            points++;
        }
        return text;
    }

    private static string? AsString(JsonNode? node) => node is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;
}
