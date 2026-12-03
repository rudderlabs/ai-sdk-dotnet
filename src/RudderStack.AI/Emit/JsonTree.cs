using System.Buffers;
using System.Globalization;
using System.Numerics;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace RudderStack.AI;

/// <summary>
/// App JSON taken once as plain values (<see cref="Dictionary{TKey,TValue}"/>, <see cref="List{T}"/>, string, long,
/// <see cref="BigInteger"/>, double, bool, null): the client serialises these, so the SDK sizes exactly what is sent
/// and the app's code in the JSON (a getter, a converter) runs once.
/// </summary>
internal static class JsonTree
{
    private const int MaxDepth = 256;
    private static readonly JsonWriterOptions WriterOptions = new() { MaxDepth = MaxDepth };
    private static readonly JsonDocumentOptions DocumentOptions = new() { MaxDepth = MaxDepth };

    /// <summary>The plain form of <paramref name="node"/>; false when it has none (a throwing getter, a cycle, too deep).</summary>
    internal static bool TrySnapshot(JsonNode? node, out object? value)
    {
        try
        {
            var buffer = new ArrayBufferWriter<byte>();
            using (var writer = new Utf8JsonWriter(buffer, WriterOptions))
            {
                Write(writer, node);
            }
            using var document = JsonDocument.Parse(buffer.WrittenMemory, DocumentOptions);
            value = FromElement(document.RootElement);
            return true;
        }
        catch (Exception ex)
        {
            DebugLog.Write("value could not be serialized", ex);
            value = null;
            return false;
        }
    }

    // Each value with its own serializer options, as the app's ToJsonString(); NaN and infinities as null, as Node sends them.
    private static void Write(Utf8JsonWriter writer, JsonNode? node)
    {
        switch (node)
        {
            case null:
                writer.WriteNullValue();
                break;
            case JsonObject o:
                writer.WriteStartObject();
                foreach (var (key, value) in o)
                {
                    writer.WritePropertyName(key);
                    Write(writer, value);
                }
                writer.WriteEndObject();
                break;
            case JsonArray a:
                writer.WriteStartArray();
                foreach (var item in a) Write(writer, item);
                writer.WriteEndArray();
                break;
            case JsonValue v when (v.TryGetValue<double>(out var d) && !double.IsFinite(d)) || (v.TryGetValue<float>(out var f) && !float.IsFinite(f)):
                writer.WriteNullValue();
                break;
            default:
                node.WriteTo(writer);
                break;
        }
    }

    internal static object? FromElement(JsonElement element) => element.ValueKind switch
    {
        JsonValueKind.Object => ObjectOf(element),
        JsonValueKind.Array => element.EnumerateArray().Select(FromElement).ToList(),
        JsonValueKind.String => element.GetString(),
        JsonValueKind.Number => NumberOf(element),
        JsonValueKind.True => true,
        JsonValueKind.False => false,
        _ => null,
    };

    internal static object? Clone(object? value) => value switch
    {
        Dictionary<string, object?> o => o.ToDictionary(p => p.Key, p => Clone(p.Value), StringComparer.Ordinal),
        List<object?> a => a.ConvertAll(Clone),
        _ => value,
    };

    /// <summary><paramref name="o"/> without <paramref name="key"/>, as a new dictionary so the order of the rest holds.</summary>
    internal static Dictionary<string, object?> Without(Dictionary<string, object?> o, string key)
    {
        var copy = new Dictionary<string, object?>(o.Count, StringComparer.Ordinal);
        foreach (var (k, v) in o)
        {
            if (k != key) copy[k] = v;
        }
        return copy;
    }

    private static Dictionary<string, object?> ObjectOf(JsonElement element)
    {
        var o = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (var p in element.EnumerateObject()) o[p.Name] = FromElement(p.Value);
        return o;
    }

    private static object NumberOf(JsonElement element)
    {
        if (element.TryGetInt64(out var l)) return l;
        var raw = element.GetRawText();
        return raw.AsSpan().IndexOfAny('.', 'e', 'E') < 0
            ? BigInteger.Parse(raw, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture)
            : element.GetDouble();
    }
}
