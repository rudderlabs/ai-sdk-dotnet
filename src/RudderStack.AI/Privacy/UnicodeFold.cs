using System.Collections.Concurrent;
using System.Globalization;
using System.Text;

namespace RudderStack.AI;

/// <summary>
/// The folded view of a text: format characters dropped, every other code point replaced by its own NFKC form (one at a
/// time, so nothing composes across characters). NFKC comes from the runtime's ICU, where a character newer than its
/// tables folds to itself; under invariant globalization, where <see cref="string.Normalize()"/> returns its input, it
/// comes from the SDK's own <see cref="NfkcTable"/>.
/// </summary>
internal static class UnicodeFold
{
    /// <summary>Folds the cache remembers; later ones are recomputed on each lookup, so memory stays bounded.</summary>
    internal const int CacheMax = 8192;

    /// <summary>Unicode 17.0 Cf code points, as <c>format_characters</c> of <c>spec/fixtures/redaction-v0.1.json</c> lists them.</summary>
    internal static readonly IReadOnlyList<string> FormatCharacters =
    [
        "00AD",
        "0600-0605",
        "061C",
        "06DD",
        "070F",
        "0890-0891",
        "08E2",
        "180E",
        "200B-200F",
        "202A-202E",
        "2060-2064",
        "2066-206F",
        "FEFF",
        "FFF9-FFFB",
        "110BD",
        "110CD",
        "13430-1343F",
        "1BCA0-1BCA3",
        "1D173-1D17A",
        "E0001",
        "E0020-E007F",
    ];

    private static readonly (int Lo, int Hi)[] FormatRanges = [.. FormatCharacters.Select(ParseRange)];

    // How each BMP code point folds: 0 not seen yet, 1 to itself, 2 to something else.
    private static readonly byte[] BmpClass = new byte[0x10000];

    // Folds of BMP code points that change and of astral ones (null: to itself), up to CacheMax.
    private static readonly ConcurrentDictionary<int, string?> Cache = new();
    private static readonly object CacheGate = new();
    private static int cached;
    private static Func<string, string> normalizer = DefaultNormalizer;

    /// <summary>NFKC of one code point's text; tests replace it to stand in for other runtime tables.</summary>
    internal static Func<string, string> Normalizer
    {
        get => normalizer;
        set
        {
            normalizer = value;
            ClearCache();
        }
    }

    internal static int CacheCount => Volatile.Read(ref cached);

    /// <summary>Whether the runtime has NFKC: under invariant globalization <see cref="string.Normalize()"/> returns its input.</summary>
    internal static bool RuntimeHasNfkc { get; } = RuntimeNormalizer("\uFF11") == "1";

    /// <summary>NFKC of one code point's text: the runtime's, or <see cref="NfkcTable"/>'s when the runtime has none.</summary>
    internal static string DefaultNormalizer(string codePoint) => RuntimeHasNfkc ? RuntimeNormalizer(codePoint) : NfkcTable.Normalize(codePoint);

    /// <summary>The runtime's NFKC. A code point it rejects (U+FFFE) folds to itself, as in Node.js.</summary>
    internal static string RuntimeNormalizer(string codePoint)
    {
        try
        {
            return codePoint.Normalize(NormalizationForm.FormKC);
        }
        catch (ArgumentException)
        {
            return codePoint;
        }
    }

    /// <summary>The folded view of <paramref name="text"/>, or <see langword="null"/> when it is the text itself.</summary>
    internal static MaskView? FoldedView(string text)
    {
        if (Ascii.IsValid(text)) return null;
        MaskView? view = null;
        for (var i = 0; i < text.Length;)
        {
            var c = text[i];
            var w = char.IsHighSurrogate(c) && i + 1 < text.Length && char.IsLowSurrogate(text[i + 1]) ? 2 : 1;
            // ASCII and lone surrogates fold to themselves.
            var folded = c < 0x80 || (w == 1 && char.IsSurrogate(c)) ? null : FoldOf(w == 2 ? char.ConvertToUtf32(c, text[i + 1]) : c);
            if (folded is not null)
            {
                view ??= MaskView.Own(text, i, text.Length + 16);
                foreach (var f in folded) view.Add(f, i, i + w);
            }
            else if (view is not null)
            {
                view.Add(c, i, i + w);
                if (w == 2) view.Add(text[i + 1], i, i + 2);
            }
            i += w;
        }
        return view;
    }

    internal static void ResetForTests() => Normalizer = DefaultNormalizer;

    // What a code point becomes in the folded view: "" for a format character, else its own NFKC form; null for itself.
    private static string? FoldOf(int cp)
    {
        if (cp < 0x10000 && BmpClass[cp] == 1) return null;
        if (Cache.TryGetValue(cp, out var known)) return known;
        var own = char.ConvertFromUtf32(cp);
        var folded = IsFormat(cp) ? "" : normalizer(own);
        var changed = folded == own ? null : folded;
        if (cp < 0x10000) BmpClass[cp] = changed is null ? (byte)1 : (byte)2;
        if (changed is not null || cp >= 0x10000) Remember(cp, changed);
        return changed;
    }

    private static void Remember(int cp, string? folded)
    {
        if (Volatile.Read(ref cached) >= CacheMax) return;
        lock (CacheGate)
        {
            if (cached < CacheMax && Cache.TryAdd(cp, folded)) cached++;
        }
    }

    private static void ClearCache()
    {
        lock (CacheGate)
        {
            Cache.Clear();
            cached = 0;
            Array.Clear(BmpClass);
        }
    }

    private static bool IsFormat(int cp)
    {
        foreach (var (lo, hi) in FormatRanges)
        {
            if (cp < lo) return false;
            if (cp <= hi) return true;
        }
        return false;
    }

    private static (int Lo, int Hi) ParseRange(string item)
    {
        var dash = item.IndexOf('-', StringComparison.Ordinal);
        var lo = int.Parse(dash < 0 ? item : item[..dash], NumberStyles.HexNumber, CultureInfo.InvariantCulture);
        return (lo, dash < 0 ? lo : int.Parse(item[(dash + 1)..], NumberStyles.HexNumber, CultureInfo.InvariantCulture));
    }
}
