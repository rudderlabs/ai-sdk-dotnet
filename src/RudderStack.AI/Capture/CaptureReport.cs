using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

namespace RudderStack.AI;

/// <summary>
/// One report's app-code results (custom <c>JsonConverter</c> output, property getters), by object identity: each runs
/// at most once per object across every value captured with this report. Not thread-safe; one report, one caller.
/// </summary>
internal sealed class CaptureReport
{
    private static readonly object Unread = new();
    private static readonly object Threw = new();

    private readonly Dictionary<object, object?[]> reads = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<object, JsonElement?> serialized = new(ReferenceEqualityComparer.Instance);

    /// <summary>Property <paramref name="index"/> of <paramref name="owner"/>, read once; false when its getter threw.</summary>
    internal bool TryRead(object owner, JsonTypeInfo info, int index, out object? value)
    {
        if (!reads.TryGetValue(owner, out var values))
        {
            values = new object?[info.Properties.Count];
            Array.Fill(values, Unread);
            reads[owner] = values;
        }
        if (ReferenceEquals(values[index], Unread))
        {
            try
            {
                values[index] = info.Properties[index].Get!(owner);
            }
            catch (Exception)
            {
                values[index] = Threw;
            }
        }
        value = values[index];
        return !ReferenceEquals(value, Threw);
    }

    /// <summary>
    /// <paramref name="value"/> serialised with its own contract (a custom converter, or one System.Text.Json writes
    /// itself), once per object; null when it failed.
    /// </summary>
    internal JsonElement? Serialize(object value, JsonTypeInfo info)
    {
        if (value.GetType().IsValueType) return SerializeNow(value, info);
        if (!serialized.TryGetValue(value, out var element)) serialized[value] = element = SerializeNow(value, info);
        return element;
    }

    private static JsonElement? SerializeNow(object value, JsonTypeInfo info)
    {
        try
        {
            return JsonSerializer.SerializeToElement(value, info);
        }
        catch (Exception)
        {
            return null;
        }
    }
}
