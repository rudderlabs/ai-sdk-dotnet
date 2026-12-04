using System.Globalization;
using System.Text;
using System.Text.Json;

namespace RudderStack.AI;

/// <summary>What the RudderStack JavaScript SDK (v3) cookies say about the visitor.</summary>
/// <param name="AnonymousId">From <c>rl_anonymous_id</c>.</param>
/// <param name="UserId">From <c>rl_user_id</c>.</param>
/// <param name="SessionId">The <c>rl_session</c> id, sent as <c>context.sessionId</c>; none once the session ended.</param>
internal readonly record struct CookieIdentity(string? AnonymousId, string? UserId, long? SessionId);

/// <summary>
/// Reads identity from the RudderStack JavaScript SDK (v3) cookies, as Node's <c>@rudderstack/analytics-js-cookies</c>
/// <c>getDecryptedValue</c> does. Legacy v1.1 <c>RudderEncrypt:</c> (AES) values are unreadable.
/// </summary>
internal static class Cookies
{
    internal const string AnonymousIdName = "rl_anonymous_id";
    internal const string UserIdName = "rl_user_id";
    internal const string SessionName = "rl_session";
    private const string EncryptedPrefix = "RS_ENC_v3_";
    private const double MaxSafeInteger = 9007199254740991;

    private static readonly string[] Names = [AnonymousIdName, UserIdName, SessionName];

    // What JavaScript's String.prototype.trim() removes (char.IsWhiteSpace adds U+0085 and lacks U+FEFF).
    private static readonly char[] JsWhitespace =
        " \t\n\v\f\r\u00a0\u1680\u2000\u2001\u2002\u2003\u2004\u2005\u2006\u2007\u2008\u2009\u200a\u2028\u2029\u202f\u205f\u3000\ufeff".ToCharArray();

    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    /// <summary>Only the RudderStack cookies of a header and a map (the map wins per name); <see langword="null"/> when none.</summary>
    internal static IReadOnlyDictionary<string, string>? RudderStackOnly(string? header, IReadOnlyDictionary<string, string>? values)
    {
        if (string.IsNullOrEmpty(header) && values is null) return null;
        var raw = Raw(header, values);
        Dictionary<string, string>? kept = null;
        foreach (var name in Names)
        {
            if (raw.TryGetValue(name, out var value)) (kept ??= new(StringComparer.Ordinal))[name] = value;
        }
        return kept;
    }

    /// <summary>Reads <c>rl_anonymous_id</c>, <c>rl_user_id</c> and the <c>rl_session</c> id. Unreadable cookies are skipped.</summary>
    internal static CookieIdentity Parse(string? header, IReadOnlyDictionary<string, string>? values = null)
    {
        if (string.IsNullOrEmpty(header) && values is null) return default;
        var raw = Raw(header, values);

        JsonElement? Read(string name)
        {
            if (!raw.TryGetValue(name, out var value)) return null;
            var decoded = Decode(value);
            if (decoded is null) DebugLog.Write($"unreadable {name} cookie (ignored)");
            return decoded;
        }

        // A string STJ cannot read (a lone surrogate escape) is unreadable: only that cookie is skipped.
        string? ReadText(string name)
        {
            try
            {
                return Text(Read(name));
            }
            catch (InvalidOperationException)
            {
                DebugLog.Write($"unreadable {name} cookie (ignored)");
                return null;
            }
        }

        var anonymousId = ReadText(AnonymousIdName);
        var userId = ReadText(UserIdName);
        var session = Read(SessionName);
        long? sessionId = session is { ValueKind: JsonValueKind.Object } s && !Ended(s) && SafeId(Property(s, "id")) is { } id
            ? id
            : null;
        return new CookieIdentity(anonymousId, userId, sessionId);
    }

    /// <summary>
    /// One cookie value as the JavaScript SDK wrote it: URL-decoded, then <c>RS_ENC_v3_</c> + base64 of UTF-8 JSON, or
    /// plain JSON. <see langword="null"/> when unreadable or JSON <c>null</c>.
    /// </summary>
    internal static JsonElement? Decode(string raw)
    {
        var value = DecodeUriComponent(raw);
        if (string.IsNullOrEmpty(value)) return null;
        if (value.StartsWith(EncryptedPrefix, StringComparison.Ordinal))
        {
            value = Encoding.UTF8.GetString(Base64(value.AsSpan(EncryptedPrefix.Length)));
        }
        try
        {
            using var document = JsonDocument.Parse(value);
            return document.RootElement.ValueKind == JsonValueKind.Null ? null : document.RootElement.Clone();
        }
        catch (Exception ex) when (ex is JsonException or ArgumentException)
        {
            return null;
        }
    }

    // Splits a Cookie header into raw (still URL-encoded) values, a repeated name keeping the last; the map wins per name.
    private static Dictionary<string, string> Raw(string? header, IReadOnlyDictionary<string, string>? values)
    {
        var raw = new Dictionary<string, string>(StringComparer.Ordinal);
        if (!string.IsNullOrEmpty(header))
        {
            foreach (var pair in header.Split(';'))
            {
                var at = pair.IndexOf('=', StringComparison.Ordinal);
                if (at < 0) continue;
                var name = pair[..at].Trim(JsWhitespace);
                if (name.Length > 0) raw[name] = pair[(at + 1)..].Trim(JsWhitespace);
            }
        }
        if (values is not null)
        {
            foreach (var name in Names)
            {
                if (values.TryGetValue(name, out var value) && value is not null) raw[name] = value;
            }
        }
        return raw;
    }

    // JavaScript's decodeURIComponent: null for a '%' without two hex digits or escapes that are not UTF-8.
    private static string? DecodeUriComponent(string s)
    {
        if (!s.Contains('%', StringComparison.Ordinal)) return s;
        var output = new StringBuilder(s.Length);
        var bytes = new List<byte>();
        for (var i = 0; i < s.Length;)
        {
            if (s[i] != '%')
            {
                output.Append(s[i++]);
                continue;
            }
            bytes.Clear();
            while (i < s.Length && s[i] == '%')
            {
                if (i + 2 >= s.Length || !char.IsAsciiHexDigit(s[i + 1]) || !char.IsAsciiHexDigit(s[i + 2])) return null;
                bytes.Add(byte.Parse(s.AsSpan(i + 1, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture));
                i += 3;
            }
            try
            {
                output.Append(StrictUtf8.GetString([.. bytes]));
            }
            catch (DecoderFallbackException)
            {
                return null;
            }
        }
        return output.ToString();
    }

    // Node's Buffer.from(text, 'base64'): standard and URL-safe alphabets, other characters skipped, stops at '='.
    private static byte[] Base64(ReadOnlySpan<char> text)
    {
        var output = new List<byte>(text.Length * 3 / 4);
        int accumulator = 0, bits = 0;
        foreach (var c in text)
        {
            if (c == '=') break;
            var value = c switch
            {
                >= 'A' and <= 'Z' => c - 'A',
                >= 'a' and <= 'z' => c - 'a' + 26,
                >= '0' and <= '9' => c - '0' + 52,
                '+' or '-' => 62,
                '/' or '_' => 63,
                _ => -1,
            };
            if (value < 0) continue;
            accumulator = (accumulator << 6) | value;
            bits += 6;
            if (bits >= 8)
            {
                bits -= 8;
                output.Add((byte)(accumulator >> bits));
                accumulator &= (1 << bits) - 1;
            }
        }
        return [.. output];
    }

    private static string? Text(JsonElement? value) =>
        value is { ValueKind: JsonValueKind.String } s && s.GetString() is { Length: > 0 } text ? text : null;

    // Number.isSafeInteger(id) && id > 0, as the JavaScript SDK reads its session id.
    private static long? SafeId(JsonElement? value) =>
        Number(value) is { } n && double.IsFinite(n) && Math.Floor(n) == n && n > 0 && n <= MaxSafeInteger ? (long)n : null;

    // An rl_session the browser SDK has already ended: past its expiry or its enabled cut-off.
    private static bool Ended(JsonElement session)
    {
        double now = RudderStackAI.Clock.GetUtcNow().ToUnixTimeMilliseconds();
        bool Past(JsonElement? t) => Number(t) is { } n && n < now;
        return Past(Property(session, "expiresAt"))
            || (Property(session, "cutOff") is { ValueKind: JsonValueKind.Object } cutOff
                && Property(cutOff, "enabled") is { ValueKind: JsonValueKind.True }
                && Past(Property(cutOff, "expiresAt")));
    }

    // As JavaScript reads a JSON number: out-of-range values become infinities.
    private static double? Number(JsonElement? value) =>
        value is { ValueKind: JsonValueKind.Number } n
        && double.TryParse(n.GetRawText(), NumberStyles.Float, CultureInfo.InvariantCulture, out var d)
            ? d
            : null;

    // JSON.parse keeps the last of repeated keys. A key STJ cannot read (a lone surrogate escape) is never the one sought.
    private static JsonElement? Property(JsonElement obj, string name)
    {
        JsonElement? found = null;
        foreach (var p in obj.EnumerateObject())
        {
            try
            {
                if (p.NameEquals(name)) found = p.Value;
            }
            catch (InvalidOperationException)
            {
                // Skipped.
            }
        }
        return found;
    }
}
