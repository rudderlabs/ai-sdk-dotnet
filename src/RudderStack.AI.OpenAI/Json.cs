using System.Text.Json;
using System.Text.Json.Nodes;

namespace RudderStack.AI.OpenAI;

// Reads over an untrusted JSON body: a missing or mistyped member gives an undefined element, never an exception.
internal static class Json
{
    // Counts stay JSON-safe integers whatever the provider sends (negative, fractional, huge).
    private const long MaxCount = 9_007_199_254_740_991;

    internal static JsonElement P(this JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) ? v : default;

    internal static bool Has(this JsonElement e, string name) => e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out _);

    internal static string? Str(this JsonElement e) => e.ValueKind == JsonValueKind.String ? e.GetString() : null;

    internal static string? NonEmpty(this JsonElement e) => e.Str() is { Length: > 0 } s ? s : null;

    internal static bool IsTrue(this JsonElement e) => e.ValueKind == JsonValueKind.True;

    internal static bool IsObject(this JsonElement e) => e.ValueKind == JsonValueKind.Object;

    internal static IEnumerable<JsonElement> Items(this JsonElement e) => e.ValueKind == JsonValueKind.Array ? e.EnumerateArray() : [];

    // A token count: 0 when missing or not a number.
    internal static long Count(this JsonElement e) => e.CountOrNull() ?? 0;

    internal static long? CountOrNull(this JsonElement e)
    {
        if (e.ValueKind != JsonValueKind.Number) return null;
        var value = e.TryGetInt64(out var l) ? l : e.TryGetDouble(out var d) && double.IsFinite(d) ? (long)Math.Clamp(d, 0, MaxCount) : 0;
        return Math.Clamp(value, 0, MaxCount);
    }

    // A tool's arguments or output: JSON text is parsed, anything else (and text that is not JSON) is kept as is.
    internal static object? ToolValue(JsonElement e)
    {
        if (e.ValueKind == JsonValueKind.Undefined) return null;
        return e.ValueKind == JsonValueKind.String ? ParseText(e.GetString()) : e;
    }

    internal static object? ParseText(string? text)
    {
        if (text is null) return null;
        try
        {
            using var document = JsonDocument.Parse(text);
            return document.RootElement.Clone();
        }
        catch (JsonException)
        {
            return text;
        }
    }

    internal static JsonNode? Node(JsonElement e) => e.ValueKind == JsonValueKind.Undefined ? null : JsonNode.Parse(e.GetRawText());
}
