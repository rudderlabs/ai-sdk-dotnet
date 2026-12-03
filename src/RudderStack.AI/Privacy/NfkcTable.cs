namespace RudderStack.AI;

/// <summary>
/// NFKC of each code point it changes, generated from ICU into <c>NfkcTable.g.cs</c>. <see cref="UnicodeFold"/> folds with
/// it under invariant globalization, where <see cref="string.Normalize()"/> returns its input, as Go ships x/text tables.
/// </summary>
internal static partial class NfkcTable
{
    // Decoded on first use: with ICU the runtime's NFKC is used instead.
    private static readonly Lazy<(int[] CodePoints, int[] Starts)> Entries = new(Decode);

    /// <summary>The code points the table changes, in order.</summary>
    internal static IReadOnlyList<int> CodePoints => Entries.Value.CodePoints;

    /// <summary>NFKC of one code point's text.</summary>
    internal static string Normalize(string codePoint) => Fold(char.ConvertToUtf32(codePoint, 0)) ?? codePoint;

    /// <summary>NFKC of <paramref name="codePoint"/>; <see langword="null"/> when it is the code point itself.</summary>
    internal static string? Fold(int codePoint)
    {
        var (codePoints, starts) = Entries.Value;
        var i = Array.BinarySearch(codePoints, codePoint);
        return i < 0 ? null : Data.Substring(starts[i] + 1, Data[starts[i]]);
    }

    // Each entry's code point, and where its fold's length is in Data.
    private static (int[] CodePoints, int[] Starts) Decode()
    {
        var codePoints = new List<int>();
        var starts = new List<int>();
        for (var i = 0; i < Data.Length; i += 1 + Data[i])
        {
            var cp = char.ConvertToUtf32(Data, i);
            codePoints.Add(cp);
            i += cp > 0xFFFF ? 2 : 1;
            starts.Add(i);
        }
        return ([.. codePoints], [.. starts]);
    }
}
