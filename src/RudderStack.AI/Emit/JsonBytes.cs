using System.Globalization;
using System.Numerics;
using System.Text;
using Newtonsoft.Json;

namespace RudderStack.AI;

/// <summary>
/// UTF-8 bytes of a <see cref="JsonTree"/> value as Node's <c>JSON.stringify</c> writes it, so properties are trimmed
/// at the same points as in the Node SDK. Doubles are counted in .NET's round-trip form, which can differ from Node's
/// by a few characters for very large or very small values.
/// </summary>
internal static class JsonBytes
{
    internal static int Of(object? value) => value switch
    {
        null => 4,
        bool b => b ? 4 : 5,
        string s => Of(s),
        long l => l.ToString(CultureInfo.InvariantCulture).Length,
        BigInteger i => i.ToString(CultureInfo.InvariantCulture).Length,
        double d => d.ToString("R", CultureInfo.InvariantCulture).Length,
        IDictionary<string, object?> o => ObjectOf(o),
        IList<object?> a => ArrayOf(a),
        _ => Encoding.UTF8.GetByteCount(JsonConvert.SerializeObject(value)),
    };

    internal static int Of(string s)
    {
        var n = 2;
        for (var i = 0; i < s.Length; i++)
        {
            if (char.IsHighSurrogate(s[i]) && i + 1 < s.Length && char.IsLowSurrogate(s[i + 1]))
            {
                n += 4;
                i++;
            }
            else
            {
                n += Unit(s[i]);
            }
        }
        return n;
    }

    /// <summary>Bytes of one UTF-16 unit that is not half of a surrogate pair, escapes counted.</summary>
    internal static int Unit(char c) => c switch
    {
        '"' or '\\' or '\b' or '\f' or '\n' or '\r' or '\t' => 2,
        < ' ' => 6,
        < (char)0x80 => 1,
        < (char)0x800 => 2,
        _ when char.IsSurrogate(c) => 6,
        _ => 3,
    };

    private static int ObjectOf(IDictionary<string, object?> o)
    {
        var n = 2 + Math.Max(o.Count - 1, 0);
        foreach (var (key, value) in o) n += Of(key) + 1 + Of(value);
        return n;
    }

    private static int ArrayOf(IList<object?> a)
    {
        var n = 2 + Math.Max(a.Count - 1, 0);
        foreach (var value in a) n += Of(value);
        return n;
    }
}
