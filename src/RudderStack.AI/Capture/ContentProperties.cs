using System.Collections.Frozen;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace RudderStack.AI;

/// <summary>Custom event properties named like content fields cannot bypass the capture policy.</summary>
internal static partial class ContentProperties
{
    // input_truncated is a boolean marker, not content, so it is not guarded.
    private static readonly FrozenSet<string> ContentFields = FrozenSet.ToFrozenSet(
    [
        "prompt_text", "response_text", "feedback_text", "intent_summary", "explanation", "call_reason", "capability_detail",
        "error_message", "input_messages", "output_text", "output_tool_calls",
    ], StringComparer.Ordinal);

    /// <summary>Warehouse-style snake_case, as content and SDK-owned property guards compare keys.</summary>
    internal static string NormalizePropertyKey(string key)
    {
        var snake = CamelBoundary().Replace(AcronymBoundary().Replace(key, "$1_$2"), "$1_$2").ToLowerInvariant();
        return NonAlphanumeric().Replace(snake, "_").Trim('_');
    }

    /// <summary>
    /// True when <paramref name="key"/> names a content field whose capture is off: the property is dropped (with one
    /// warning per name). Check it before reading the value, so no app serializer runs for it.
    /// </summary>
    internal static bool DropContentProperty(string key, ResolvedCapture capture)
    {
        var field = NormalizePropertyKey(key);
        if (!ContentFields.Contains(field) || capture.CapturesField(field)) return false;
        Warnings.Once(
            "content-property:" + field,
            $"custom property {key} was dropped because content capture is off; use a non-content property name");
        return true;
    }

    /// <summary>Removes the custom properties <see cref="DropContentProperty"/> drops.</summary>
    internal static void DropContentProperties(JsonObject props, ResolvedCapture capture)
    {
        foreach (var key in props.Select(p => p.Key).ToList())
        {
            if (DropContentProperty(key, capture)) props.Remove(key);
        }
    }

    [GeneratedRegex("([A-Z]+)([A-Z][a-z])", RegexOptions.CultureInvariant)]
    private static partial Regex AcronymBoundary();

    [GeneratedRegex("([a-z0-9])([A-Z])", RegexOptions.CultureInvariant)]
    private static partial Regex CamelBoundary();

    [GeneratedRegex("[^a-z0-9]+", RegexOptions.CultureInvariant)]
    private static partial Regex NonAlphanumeric();
}
