using System.Text;
using System.Text.Json;

namespace RudderStack.AI.OpenAI;

// Adds stream_options.include_usage to a request body at the text level: every other byte (unknown fields, key order,
// number formats, escapes) reaches the provider as the app wrote it.
internal static class StreamOptionsInjector
{
    private static readonly JsonReaderOptions Lenient = new() { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip };

    // The body with usage asked for; null when the caller already asked (nothing is added or hidden) or the body is not an object.
    internal static byte[]? Inject(byte[] body)
    {
        try
        {
            return InjectCore(body);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static byte[]? InjectCore(byte[] body)
    {
        var reader = new Utf8JsonReader(body, Lenient);
        if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject) return null;
        var afterOpen = (int)reader.BytesConsumed;
        var lastEnd = afterOpen;
        var hasProperties = false;
        (int Start, int End)? options = null;
        var optionsIsObject = false;
        while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
        {
            hasProperties = true;
            var isOptions = reader.ValueTextEquals("stream_options"u8);
            reader.Read();
            var start = (int)reader.TokenStartIndex;
            var isObject = reader.TokenType == JsonTokenType.StartObject;
            reader.Skip();
            lastEnd = (int)reader.BytesConsumed;
            if (!isOptions) continue;
            options = (start, lastEnd);
            optionsIsObject = isObject;
        }
        if (options is not { } o)
        {
            return Insert(body, lastEnd, (hasProperties ? "," : "") + "\"stream_options\":{\"include_usage\":true}");
        }
        if (!optionsIsObject) return Replace(body, o.Start, o.End, "{\"include_usage\":true}");

        var inner = new Utf8JsonReader(body.AsSpan(o.Start, o.End - o.Start), Lenient);
        inner.Read();
        var innerEnd = o.Start + (int)inner.BytesConsumed;
        var innerHasProperties = false;
        (int Start, int End)? usage = null;
        var usageSet = false;
        while (inner.Read() && inner.TokenType == JsonTokenType.PropertyName)
        {
            innerHasProperties = true;
            var isUsage = inner.ValueTextEquals("include_usage"u8);
            inner.Read();
            var start = o.Start + (int)inner.TokenStartIndex;
            usageSet = isUsage && inner.TokenType == JsonTokenType.True;
            inner.Skip();
            innerEnd = o.Start + (int)inner.BytesConsumed;
            if (isUsage) usage = (start, innerEnd);
        }
        if (usageSet) return null;
        return usage is { } u
            ? Replace(body, u.Start, u.End, "true")
            : Insert(body, innerEnd, (innerHasProperties ? "," : "") + "\"include_usage\":true");
    }

    private static byte[] Insert(byte[] body, int at, string text) => Replace(body, at, at, text);

    private static byte[] Replace(byte[] body, int start, int end, string text)
    {
        var added = Encoding.UTF8.GetBytes(text);
        var result = new byte[body.Length - (end - start) + added.Length];
        body.AsSpan(0, start).CopyTo(result);
        added.CopyTo(result, start);
        body.AsSpan(end).CopyTo(result.AsSpan(start + added.Length));
        return result;
    }
}
