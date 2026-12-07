using System.Globalization;
using System.Numerics;
using System.Text;

namespace RudderStack.AI.Check;

// Python's repr and json.dumps(sort_keys=True), shared by the checker reports.
internal static class Python
{
    internal static IEnumerable<int> CodePoints(string s)
    {
        for (var i = 0; i < s.Length; i++)
        {
            if (char.IsHighSurrogate(s[i]) && i + 1 < s.Length && char.IsLowSurrogate(s[i + 1]))
                yield return char.ConvertToUtf32(s[i], s[++i]);
            else yield return s[i];
        }
    }
    internal static readonly IComparer<string> CodePointComparer = Comparer<string>.Create((a, b) =>
    {
        using var x = CodePoints(a).GetEnumerator();
        using var y = CodePoints(b).GetEnumerator();
        while (true)
        {
            var nx = x.MoveNext();
            var ny = y.MoveNext();
            if (!nx || !ny) return nx.CompareTo(ny);
            var d = x.Current.CompareTo(y.Current);
            if (d != 0) return d;
        }
    });
    internal static List<string> Sorted(IEnumerable<string> values) => [.. values.Order(CodePointComparer)];
    private static string Hex(int n, int width) => n.ToString($"x{width}", CultureInfo.InvariantCulture);
    private static string Character(int c) => c > 0xffff ? char.ConvertFromUtf32(c) : ((char)c).ToString();
    private static bool Printable(int c)
    {
        if (c == 32) return true;
        if (c is >= 0xd800 and <= 0xdfff) return false;
        var category = Rune.GetUnicodeCategory(new Rune(c));
        return category is (>= UnicodeCategory.UppercaseLetter and <= UnicodeCategory.OtherNumber)
            or (>= UnicodeCategory.ConnectorPunctuation and <= UnicodeCategory.OtherSymbol);
    }
    private static string String(string s, bool json)
    {
        var quote = json ? '"' : s.Contains('\'') && !s.Contains('"') ? '"' : '\'';
        var output = new StringBuilder().Append(quote);
        foreach (var c in CodePoints(s))
        {
            if (c == quote || c == '\\')
            {
                output.Append('\\').Append((char)c);
            }
            else if (c == '\t')
            {
                output.Append("\\t");
            }
            else if (c == '\n')
            {
                output.Append("\\n");
            }
            else if (c == '\r')
            {
                output.Append("\\r");
            }
            else if (json && c == '\b')
            {
                output.Append("\\b");
            }
            else if (json && c == '\f')
            {
                output.Append("\\f");
            }
            else if (c is >= 0x20 and < 0x7f || (!json && Printable(c)))
            {
                output.Append(Character(c));
            }
            else if (!json)
            {
                output.Append(c <= 0xff ? "\\x" + Hex(c, 2) : c <= 0xffff ? "\\u" + Hex(c, 4) : "\\U" + Hex(c, 8));
            }
            else if (c <= 0xffff)
            {
                output.Append("\\u").Append(Hex(c, 4));
            }
            else
            {
                var pair = char.ConvertFromUtf32(c);
                output.Append("\\u").Append(Hex(pair[0], 4)).Append("\\u").Append(Hex(pair[1], 4));
            }
        }
        return output.Append(quote).ToString();
    }
    internal static string Float(double x)
    {
        if (double.IsNaN(x)) return "nan";
        if (double.IsInfinity(x)) return x > 0 ? "inf" : "-inf";
        var sign = double.IsNegative(x) ? "-" : "";
        var parts = Math.Abs(x).ToString("R", CultureInfo.InvariantCulture).ToLowerInvariant().Split('e');
        var mantissa = parts[0];
        var point = (parts.Length > 1 ? int.Parse(parts[1], CultureInfo.InvariantCulture) : 0) + (mantissa.Contains('.') ? mantissa.IndexOf('.') : mantissa.Length);
        var digits = mantissa.Replace(".", "", StringComparison.Ordinal);
        while (digits.Length > 1 && digits[0] == '0') { digits = digits[1..]; point--; }
        digits = digits.TrimEnd('0');
        if (digits.Length == 0) { digits = "0"; point = 1; }
        if (point <= -4 || point > 16)
        {
            var e = point - 1;
            return sign + digits[0] + (digits.Length > 1 ? "." + digits[1..] : "") + "e" + (e < 0 ? "-" : "+") + Math.Abs(e).ToString("D2", CultureInfo.InvariantCulture);
        }
        if (point <= 0) return sign + "0." + new string('0', -point) + digits;
        if (point >= digits.Length) return sign + digits + new string('0', point - digits.Length) + ".0";
        return sign + digits[..point] + "." + digits[point..];
    }
    internal static string Repr(object? value) => value switch
    {
        null => "None",
        bool b => b ? "True" : "False",
        string s => String(s, false),
        BigInteger n => n.ToString(CultureInfo.InvariantCulture),
        int n => n.ToString(CultureInfo.InvariantCulture),
        double d => Float(d),
        IEnumerable<string> a => "[" + string.Join(", ", a.Select(s => String(s, false))) + "]",
        List<object?> a => "[" + string.Join(", ", a.Select(Repr)) + "]",
        Dictionary<string, object?> m => "{" + string.Join(", ", m.Select(p => String(p.Key, false) + ": " + Repr(p.Value))) + "}",
        _ => throw new InvalidOperationException("Not a JSON value")
    };
    internal static string Tuple(IEnumerable<object?> values)
    {
        var items = values.Select(Repr).ToList();
        return "(" + string.Join(", ", items) + (items.Count == 1 ? "," : "") + ")";
    }
    internal static string TypeName(object? v) => v switch { null => "NoneType", string => "str", BigInteger => "int", double => "float", bool => "bool", List<object?> => "list", _ => "dict" };
    internal static string Dumps(object? v, int? indent = null, int level = 0)
    {
        // Append each value once: assembling indented subtree strings repeatedly copies
        // every descendant's padding and becomes prohibitive for deep captures.
        var output = new StringBuilder();
        void Pad(int depth)
        {
            if (indent != null) output.Append('\n').Append(' ', indent.Value * depth);
        }
        void Write(object? value, int depth)
        {
            if (value == null) { output.Append("null"); return; }
            if (value is string s) { output.Append(String(s, true)); return; }
            if (value is bool b) { output.Append(b ? "true" : "false"); return; }
            if (value is BigInteger n) { output.Append(n.ToString(CultureInfo.InvariantCulture)); return; }
            if (value is double d)
            {
                output.Append(double.IsNaN(d) ? "NaN" : double.IsInfinity(d) ? d > 0 ? "Infinity" : "-Infinity" : Float(d));
                return;
            }
            var array = value as List<object?>;
            var first = true;
            void Item(string? key, object? item)
            {
                if (!first) output.Append(indent == null ? ", " : ",");
                Pad(depth + 1);
                if (key != null) output.Append(String(key, true)).Append(": ");
                Write(item, depth + 1);
                first = false;
            }
            output.Append(array != null ? '[' : '{');
            if (array != null)
            {
                foreach (var item in array) Item(null, item);
            }
            else
            {
                var map = Json.Obj(value);
                foreach (var key in Sorted(map.Keys)) Item(key, map[key]);
            }
            if (!first) Pad(depth);
            output.Append(array != null ? ']' : '}');
        }
        Write(v, level);
        return output.ToString();
    }
}
