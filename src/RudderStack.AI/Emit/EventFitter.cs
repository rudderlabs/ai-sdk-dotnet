extern alias Rudder;

using Rudder::RudderStack.Model;

namespace RudderStack.AI;

/// <summary>One track message before the client's <c>Track</c>; the fitter replaces its properties and context.</summary>
internal sealed class MessageDraft(
    string? userId, string? anonymousId, string eventName, Dictionary<string, object?> properties, RudderContext context, DateTime timestamp)
{
    internal string? UserId { get; } = userId;

    internal string? AnonymousId { get; } = anonymousId;

    internal string Event { get; } = eventName;

    internal Dictionary<string, object?> Properties { get; set; } = properties;

    internal RudderContext Context { get; set; } = context;

    internal DateTime Timestamp { get; } = timestamp;
}

/// <summary>Keeps events within the RudderStack client's size limit, trimming in the Node SDK's order.</summary>
internal static class EventFitter
{
    /// <summary>Budget for an event's <c>properties</c>, in UTF-8 bytes; identical in Node, Python and Go.</summary>
    internal const int MaxPropertiesBytes = 30_000;

    /// <summary>
    /// Budget for the whole message as the client serialises it, in UTF-8 bytes: Node's limit. The client drops a
    /// message over 32 KiB counted in UTF-16 units, never more than its UTF-8 bytes, so a fitted message always passes.
    /// </summary>
    internal const int MaxMessageBytes = (32 * 1024) - 512;

    private const string TooLarge = "event-too-large";
    private const string DroppedTooLarge = "event-dropped-too-large";
    internal const string DroppedUnserializable = "event-dropped-unserializable";

    private static readonly string[] OutputKeys = ["output_text", "output_tool_calls"];
    private static readonly string[] TextKeys = ["output_text", "output_tool_calls", "response_text", "prompt_text"];
    // Only the SDK's own requested_fields: an app's custom property of that name stays.
    private static readonly string[] ElicitationTextKeys = [.. TextKeys, "requested_fields"];
    private static readonly string[] BreakdownKeys = ["tool_breakdown", "usage_breakdown"];

    /// <summary>
    /// <paramref name="properties"/> within <paramref name="budget"/> bytes, so an oversized event keeps its metrics:
    /// <c>input_messages</c> shrink first (after output that overflows on its own), then captured text goes
    /// (<c>output_text</c>, <c>output_tool_calls</c>, <c>response_text</c>, <c>prompt_text</c>, an elicitation's <c>requested_fields</c>), then
    /// <c>action_details.feedback_text</c>, then breakdown entries from the end. Never changes its input.
    /// </summary>
    internal static Dictionary<string, object?> FitProperties(string eventName, Dictionary<string, object?> properties, int budget = MaxPropertiesBytes, bool client = false)
    {
        // client: sized as the RudderStack client writes them, for a budget that is the message's own limit.
        int Size(object? value) => JsonBytes.Of(value, client);
        if (Size(properties) <= budget) return properties;
        var p = new Dictionary<string, object?>(properties, StringComparer.Ordinal);
        bool Fits() => Size(p) <= budget;
        Dictionary<string, object?> Trimmed()
        {
            // A smaller budget is the room the rest of the message leaves: the limit hit is the message's.
            var limit = budget == MaxPropertiesBytes ? "30000 bytes" : "32 KiB";
            Warnings.Once(TooLarge, $"{eventName} was over {limit}; trimmed it");
            return p;
        }

        if (p.GetValueOrDefault("input_messages") is List<object?> input)
        {
            // Output that overflows on its own goes first, so the input is not shortened for nothing.
            var rest = JsonTree.Without(p, "input_messages");
            foreach (var key in OutputKeys)
            {
                if (Size(rest) <= budget) break;
                rest = JsonTree.Without(rest, key);
                p = JsonTree.Without(p, key);
            }
            if (Fits()) return Trimmed();
            p["input_truncated"] = true;
            if (InputTrimmer.Trim(input, Size(p) - budget, client) is { } fitted) p["input_messages"] = fitted;
            else p = JsonTree.Without(JsonTree.Without(p, "input_messages"), "input_truncated");
            if (Fits()) return Trimmed();
        }
        foreach (var key in eventName == "mcp_elicitation_completed" ? ElicitationTextKeys : TextKeys)
        {
            if (!p.ContainsKey(key)) continue;
            p = JsonTree.Without(p, key);
            if (Fits()) return Trimmed();
        }
        if (p.GetValueOrDefault("action_details") is Dictionary<string, object?> details && details.ContainsKey("feedback_text"))
        {
            p["action_details"] = JsonTree.Without(details, "feedback_text");
            if (Fits()) return Trimmed();
        }
        foreach (var key in BreakdownKeys)
        {
            if (p.GetValueOrDefault(key) is not List<object?> entries) continue;
            var kept = new List<object?>(entries);
            p[key] = kept;
            while (kept.Count > 0 && !Fits()) kept.RemoveAt(kept.Count - 1);
            if (kept.Count == 0) p = JsonTree.Without(p, key);
            if (Fits()) return Trimmed();
        }
        return Trimmed();
    }

    /// <summary>
    /// Keeps <paramref name="message"/> under <see cref="MaxMessageBytes"/> as the client serialises it: properties
    /// shrink into the room the rest leaves, then the app's context goes (our <c>wrapperLibrary</c> stays, an outer one
    /// nested in it last), else the event is dropped with a warning (false).
    /// </summary>
    internal static bool FitMessage(MessageDraft message, string integration)
    {
        int measured;
        bool Fits() => (measured = ClientEnvelopeSize.Measure(message)) is >= 0 and < MaxMessageBytes;
        void Refit() => message.Properties = FitProperties(message.Event, message.Properties, MaxMessageBytes - 1 - Rest(message), client: true);

        if (Fits()) return true;
        var untrimmed = message.Properties;
        Refit();
        if (Fits()) return true;
        var oursOnly = new RudderContext();
        if (message.Context.TryGetValue(WrapperLibrary.Key, out var ours)) oursOnly[WrapperLibrary.Key] = ours;
        foreach (var fallback in new[] { oursOnly, WrapperLibrary.MessageContext(null, integration, null) })
        {
            message.Context = fallback;
            message.Properties = untrimmed;
            Refit();
            if (Fits()) return true;
        }
        if (measured < 0) Warnings.Once(DroppedUnserializable, $"{message.Event} could not be serialized; dropped it");
        else Warnings.Once(DroppedTooLarge, $"{message.Event} was over 32 KiB after trimming; dropped it");
        return false;
    }

    // Bytes of everything but the properties' own JSON.
    private static int Rest(MessageDraft message)
    {
        var properties = message.Properties;
        message.Properties = [];
        try
        {
            return ClientEnvelopeSize.Measure(message) - 2;
        }
        finally
        {
            message.Properties = properties;
        }
    }
}

/// <summary>Node's <c>trimInputMessages</c>: GenAI input messages shortened by a number of bytes.</summary>
internal static class InputTrimmer
{
    private static readonly HashSet<string> ContentKeys = new(StringComparer.Ordinal) { "content", "response", "arguments" };

    /// <summary>
    /// <paramref name="messages"/> at least <paramref name="over"/> bytes shorter: the oldest after the leading
    /// <c>system</c> ones go first (the last always stays), then the longest content string loses its tail (ties to the
    /// first; <c>system</c> strings only when nothing else is left). Null when every string is empty and it is still over.
    /// </summary>
    internal static List<object?>? Trim(List<object?> messages, int over, bool client = false)
    {
        var kept = new List<object?>(messages);
        var lead = kept.FindIndex(m => !IsSystem(m));
        var first = lead == -1 ? kept.Count : lead;
        // One RemoveRange: a RemoveAt per message shifts the rest each time, quadratic in long histories.
        var keepFrom = first;
        while (over > 0 && keepFrom < kept.Count - 1)
        {
            over -= JsonBytes.Of(kept[keepFrom], client) + 1;
            keepFrom++;
        }
        kept.RemoveRange(first, keepFrom - first);
        if (over <= 0) return kept;
        var copy = (List<object?>)JsonTree.Clone(kept)!;
        // Each leaf is cut to empty before the next is touched, so one stable sort gives the order the cuts take.
        var all = new List<Leaf>();
        foreach (var m in copy) Leaves(m, all, IsSystem(m), inContent: false);
        foreach (var target in all.Where(l => l.Length > 0).OrderBy(l => l.System).ThenByDescending(l => l.Length))
        {
            var text = target.Text;
            var end = text.Length;
            while (end > 0 && over > 0)
            {
                var pair = end >= 2 && char.IsLowSurrogate(text[end - 1]) && char.IsHighSurrogate(text[end - 2]);
                over -= pair ? 4 : JsonBytes.Unit(text[end - 1], client);
                end -= pair ? 2 : 1;
            }
            target.Set(text[..end]);
            if (over <= 0) return copy;
        }
        return null;
    }

    private static bool IsSystem(object? message) =>
        message is Dictionary<string, object?> m && m.GetValueOrDefault("role") is "system";

    private static void Leaves(object? value, List<Leaf> into, bool system, bool inContent)
    {
        if (value is Dictionary<string, object?> o)
        {
            foreach (var (key, v) in o) Visit(o, key, v, inContent || ContentKeys.Contains(key));
        }
        else if (value is List<object?> a)
        {
            for (var i = 0; i < a.Count; i++) Visit(a, i, a[i], inContent);
        }

        void Visit(object holder, object key, object? v, bool content)
        {
            if (v is string s)
            {
                if (content) into.Add(new Leaf(holder, key, CodePoints(s), system));
            }
            else
            {
                Leaves(v, into, system, content);
            }
        }
    }

    private static int CodePoints(string s)
    {
        var n = s.Length;
        for (var i = 0; i + 1 < s.Length; i++)
        {
            if (char.IsHighSurrogate(s[i]) && char.IsLowSurrogate(s[i + 1]))
            {
                n--;
                i++;
            }
        }
        return n;
    }

    /// <summary>A content string a trim may shorten, and where it lives.</summary>
    private sealed record Leaf(object Holder, object Key, int Length, bool System)
    {
        internal string Text => (string)(Holder is Dictionary<string, object?> o ? o[(string)Key] : ((List<object?>)Holder)[(int)Key])!;

        internal void Set(string text)
        {
            if (Holder is Dictionary<string, object?> o) o[(string)Key] = text;
            else ((List<object?>)Holder)[(int)Key] = text;
        }
    }
}
