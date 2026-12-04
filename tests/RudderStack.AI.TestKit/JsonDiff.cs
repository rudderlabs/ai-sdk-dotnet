using System.Text.Encodings.Web;
using System.Text.Json;

namespace RudderStack.AI.TestKit;

// FIXTURE-FORMAT.md "Then compare": objects by key set, arrays by position, numbers within a relative 1e-9.
internal static class JsonDiff
{
    private static readonly JsonSerializerOptions Readable = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    public static List<string> Differences(JsonElement expected, JsonElement actual, bool exactNumbers)
    {
        var differences = new List<string>();
        Walk(expected, actual, exactNumbers, "", differences);
        return differences;
    }

    private static void Walk(JsonElement expected, JsonElement actual, bool exact, string path, List<string> differences)
    {
        switch (expected.ValueKind, actual.ValueKind)
        {
            case (JsonValueKind.Number, JsonValueKind.Number):
                var different = exact
                    ? Canonical(expected.GetRawText()) != Canonical(actual.GetRawText())
                    : Math.Abs(expected.GetDouble() - actual.GetDouble()) > 1e-9 * Math.Max(1, Math.Abs(expected.GetDouble()));
                if (different) differences.Add(Difference(path, expected, actual));
                return;
            case (JsonValueKind.Array, JsonValueKind.Array):
                var length = expected.GetArrayLength();
                if (length != actual.GetArrayLength())
                {
                    differences.Add($"{path}: expected {length} items, got {actual.GetArrayLength()}");
                    return;
                }
                for (var i = 0; i < length; i++) Walk(expected[i], actual[i], exact, $"{path}[{i}]", differences);
                return;
            case (JsonValueKind.Object, JsonValueKind.Object):
                var keys = expected.EnumerateObject().Select(p => p.Name)
                    .Union(actual.EnumerateObject().Select(p => p.Name))
                    .Order(StringComparer.Ordinal);
                foreach (var key in keys)
                {
                    var at = path.Length == 0 ? key : path + "." + key;
                    var hasExpected = expected.TryGetProperty(key, out var e2);
                    var hasActual = actual.TryGetProperty(key, out var a2);
                    if (hasExpected && hasActual) Walk(e2, a2, exact, at, differences);
                    else differences.Add($"{at}: expected {(hasExpected ? Text(e2) : "(absent)")}, got {(hasActual ? Text(a2) : "(absent)")}");
                }
                return;
            default:
                if (Text(expected) != Text(actual)) differences.Add(Difference(path, expected, actual));
                return;
        }
    }

    // The raw JSON number as sign + significant digits + exponent, so 0, 0.0, -0 and 1e2 == 100 compare
    // equal without rounding through double.
    private static string Canonical(string raw)
    {
        var negative = raw[0] == '-';
        var body = negative ? raw[1..] : raw;
        var exponent = 0L;
        var at = body.IndexOfAny(['e', 'E']);
        if (at >= 0)
        {
            exponent = long.Parse(body[(at + 1)..], System.Globalization.CultureInfo.InvariantCulture);
            body = body[..at];
        }
        var dot = body.IndexOf('.');
        if (dot >= 0)
        {
            exponent -= body.Length - dot - 1;
            body = body.Remove(dot, 1);
        }
        body = body.TrimStart('0');
        var trimmed = body.TrimEnd('0');
        if (trimmed.Length == 0) return "0";
        exponent += body.Length - trimmed.Length;
        return $"{(negative ? "-" : "")}{trimmed}e{exponent}";
    }

    private static string Difference(string path, JsonElement expected, JsonElement actual) =>
        $"{path}: expected {Text(expected)}, got {Text(actual)}";

    private static string Text(JsonElement e) => JsonSerializer.Serialize(e, Readable);
}
