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

    // A blob loses its content; a data: URI part becomes a blob with its mime_type, else the URI's media type.
    private static void InlineFree(JsonObject part)
    {
        var type = AsString(part["type"]);
        if (type == "blob")
        {
            part.Remove("content");
            return;
        }
        if (type != "uri" || AsString(part["uri"]) is not { } uri || !uri.StartsWith("data:", StringComparison.OrdinalIgnoreCase)) return;
        part.Remove("uri");
        part["type"] = "blob";
        if (!string.IsNullOrEmpty(AsString(part["mime_type"]))) return;
        part.Remove("mime_type");
        var end = uri.AsSpan(5).IndexOfAny(';', ',');
        var mime = end < 0 ? uri[5..] : uri.Substring(5, end);
        if (mime.Length > 0) part["mime_type"] = mime;
    }

    // { name, arguments? } for each call with a name; JSON text arguments are parsed. One budget for the field.
    private static JsonArray? ToolCalls(object? field, CaptureReport report)
    {
        var budget = new CaptureBudget();
        if (ValueCapture.Capture(field, budget, report) is not JsonArray captured) return null;
        var calls = new JsonArray();
        foreach (var item in captured)
        {
            if (item is not JsonObject t || AsString(t["name"]) is not { Length: > 0 } name) continue;
            var call = new JsonObject { ["name"] = name };
            if (t.TryGetPropertyValue("arguments", out var arguments))
            {
                call["arguments"] = AsString(arguments) is { } json && Parse(json) is { } parsed && ValueCapture.TryCapture(parsed, budget, out var node, report)
                    ? node
                    : arguments?.DeepClone();
            }
            calls.Add(call);
        }
        if (calls.Count == 0) return null;
        CapStrings(calls);
        return calls;
    }

    private static JsonNode? Parse(string json)
    {
        try
        {
            return JsonNode.Parse(json);
        }
        catch (JsonException)
        {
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
                    else cut |= CapStrings(o[key]);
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
                    else cut |= CapStrings(a[i]);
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
