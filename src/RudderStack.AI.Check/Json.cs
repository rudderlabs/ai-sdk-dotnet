using System.Globalization;
using System.Numerics;
using System.Text;
using System.Text.RegularExpressions;

namespace RudderStack.AI.Check;

// Keep JSON integers exact, floats distinct, and object insertion order (including duplicate keys).
internal static partial class Json
{
    internal const int MaxNestingDepth = 10_000;

    [GeneratedRegex("\\r\\n|\\r|\\n")]
    private static partial Regex LineBreak();
    [GeneratedRegex("^[ \\t\\f\\v]*\\z")]
    private static partial Regex Blank();
    [GeneratedRegex("^[0-9a-fA-F]{4}\\z")]
    private static partial Regex HexDigits();
    [GeneratedRegex(@"-?(?:0|[1-9][0-9]*)(\.[0-9]+)?([eE][-+]?[0-9]+)?")]
    private static partial Regex NumberPattern();
    internal static Dictionary<string, object?> Obj(object? v) => v as Dictionary<string, object?> ?? [];
    internal static object? Get(Dictionary<string, object?> m, string k) => m.GetValueOrDefault(k);
    internal static bool Is(object? a, string b) => a is string s && s == b;
    internal static bool Truthy(object? v) => v switch
    {
        null => false,
        bool b => b,
        string s => s.Length > 0,
        BigInteger n => n != 0,
        double n => n != 0,
        List<object?> a => a.Count > 0,
        Dictionary<string, object?> o => o.Count > 0,
        _ => true
    };
    internal static object? Or(object? a, object? b) => Truthy(a) ? a : b;
    internal static string? Key(object? v) => v is string s && s.Length > 0 ? s : null;
    internal static string Text(object? v) => v as string ?? Python.Repr(v);
    internal static bool Number(object? v) => v is BigInteger or double;
    internal static bool OrderedNumber(object? v) => Number(v) && !(v is double d && double.IsNaN(d));
    internal static bool Integer(object? v) => v is BigInteger || (v is double d && double.IsFinite(d) && Math.Truncate(d) == d);
    internal static double Numeric(object? v) => v is BigInteger b ? (double)b : (double)v!;
    internal static int CompareNumbers(object? a, object? b)
    {
        if (a is BigInteger x && b is BigInteger y) return x.CompareTo(y);
        if (a is BigInteger && b is double infinity && double.IsInfinity(infinity)) return infinity > 0 ? -1 : 1;
        if (a is BigInteger ai && b is double bd && double.IsFinite(bd))
        {
            var integral = new BigInteger(bd);
            var cmp = ai.CompareTo(integral);
            return cmp != 0 ? cmp : -bd.CompareTo(Math.Truncate(bd));
        }
        if (a is double ad && b is BigInteger) return -CompareNumbers(b, ad);
        return Numeric(a).CompareTo(Numeric(b));
    }
    internal static bool Equal(object? a, object? b)
    {
        if (a is Dictionary<string, object?> x && b is Dictionary<string, object?> y)
            return x.Count == y.Count && x.All(p => y.ContainsKey(p.Key) && Equal(p.Value, y[p.Key]));
        if (a is List<object?> l && b is List<object?> r)
            return l.Count == r.Count && l.Zip(r).All(p => Equal(p.First, p.Second));
        if ((a is double ad && double.IsNaN(ad)) || (b is double bd && double.IsNaN(bd))) return false;
        if (Number(a) && Number(b)) return CompareNumbers(a, b) == 0;
        return Equals(a, b);
    }
    internal static string ReadText(string path) => new UTF8Encoding(false, true).GetString(File.ReadAllBytes(path));
    internal static List<Dictionary<string, object?>> Load(string path)
    {
        string content;
        try { content = ReadText(path); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or DecoderFallbackException or ArgumentException)
        { throw new CheckError($"{path}: cannot read file"); }
        var messages = new List<Dictionary<string, object?>>();
        var lines = LineBreak().Split(content);
        for (var i = 0; i < lines.Length; i++)
        {
            if (Blank().IsMatch(lines[i])) continue;
            object? message;
            try { message = Parse(lines[i]); }
            catch (FormatException) { throw new CheckError($"{path}:{i + 1}: not valid JSON"); }
            if (message is not Dictionary<string, object?> m) throw new CheckError($"{path}:{i + 1}: not a JSON object");
            messages.Add(m);
        }
        return messages;
    }
    internal static List<Dictionary<string, object?>> Tracks(IEnumerable<Dictionary<string, object?>> messages) =>
        [.. messages.Where(m => (!m.ContainsKey("type") || Is(Get(m, "type"), "track")) && Key(Get(m, "event")) != null)];

    internal static object? Parse(string text, bool constants = false)
    {
        var i = 0;
        char Peek() => i < text.Length ? text[i] : '\0';
        void Space() { while (i < text.Length && " \t\r\n".Contains(text[i])) i++; }
        FormatException Bad() => new($"invalid JSON at {i}");
        object? Literal(string word, object? value)
        {
            if (!text.AsSpan(i).StartsWith(word, StringComparison.Ordinal)) throw Bad();
            i += word.Length;
            return value;
        }
        string Str()
        {
            i++;
            var output = new StringBuilder();
            while (true)
            {
                if (i >= text.Length || text[i] < ' ') throw Bad();
                var c = text[i++];
                if (c == '"') return output.ToString();
                if (c != '\\') { output.Append(c); continue; }
                if (i >= text.Length) throw Bad();
                var e = text[i++];
                if (e == 'u')
                {
                    if (i + 4 > text.Length || !HexDigits().IsMatch(text.AsSpan(i, 4))) throw Bad();
                    output.Append((char)int.Parse(text.AsSpan(i, 4), NumberStyles.HexNumber, CultureInfo.InvariantCulture));
                    i += 4;
                }
                else
                {
                    output.Append(e switch { '"' => '"', '\\' => '\\', '/' => '/', 'b' => '\b', 'f' => '\f', 'n' => '\n', 'r' => '\r', 't' => '\t', _ => throw Bad() });
                }
            }
        }
        object? Value(int depth = 0)
        {
            Space();
            var c = Peek();
            // Reject excessive nesting before recursion can exhaust the process stack.
            if (depth >= MaxNestingDepth && c is '{' or '[') throw Bad();
            if (c == '{')
            {
                i++;
                var m = new Dictionary<string, object?>();
                Space();
                if (Peek() == '}') { i++; return m; }
                while (true)
                {
                    Space();
                    if (Peek() != '"') throw Bad();
                    var k = Str();
                    Space();
                    if (Peek() != ':') throw Bad();
                    i++;
                    m[k] = Value(depth + 1);
                    Space();
                    var next = Peek();
                    i++;
                    if (next == '}') return m;
                    if (next != ',') throw Bad();
                }
            }
            if (c == '[')
            {
                i++;
                var a = new List<object?>();
                Space();
                if (Peek() == ']') { i++; return a; }
                while (true)
                {
                    a.Add(Value(depth + 1));
                    Space();
                    var next = Peek();
                    i++;
                    if (next == ']') return a;
                    if (next != ',') throw Bad();
                }
            }
            if (c == '"') return Str();
            if (c == 't') return Literal("true", true);
            if (c == 'f') return Literal("false", false);
            if (c == 'n') return Literal("null", null);
            if (constants && c == 'N') return Literal("NaN", double.NaN);
            if (constants && c == 'I') return Literal("Infinity", double.PositiveInfinity);
            if (constants && text.AsSpan(i).StartsWith("-Infinity", StringComparison.Ordinal)) return Literal("-Infinity", double.NegativeInfinity);
            var match = NumberPattern().Match(text, i);
            if (!match.Success || match.Index != i) throw Bad();
            i += match.Length;
            if (match.Groups[1].Success || match.Groups[2].Success) return double.Parse(match.Value, CultureInfo.InvariantCulture);
            if (match.Value.TrimStart('-').Length > 4300) throw Bad();
            return BigInteger.Parse(match.Value, CultureInfo.InvariantCulture);
        }
        var result = Value();
        Space();
        if (i != text.Length) throw Bad();
        return result;
    }
}

internal sealed class CheckError(string message) : Exception(message);
internal sealed class UsageError(string message) : Exception(message);
