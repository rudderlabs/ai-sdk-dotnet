namespace RudderStack.AI;

/// <summary>
/// Text as the rules see it, one entry per UTF-16 unit (Go <c>redact_fold.go</c>): unit <c>i</c> came from the text's
/// range <c>[start[i], end[i])</c>, and <c>tok[i]</c> is 0 for a unit of the text or the id of the replacement it is part
/// of. Units of one code point share its range, so a replacement never covers part of one.
/// </summary>
internal sealed class MaskView
{
    private char[] chars;
    private int[] start;
    private int[] end;
    private int[] tok;
    private int count;

    private MaskView(int capacity)
    {
        capacity = Math.Max(capacity, 16);
        chars = new char[capacity];
        start = new int[capacity];
        end = new int[capacity];
        tok = new int[capacity];
    }

    internal string Text => new(chars, 0, count);

    /// <summary>The text itself.</summary>
    internal static MaskView Own(string text) => Own(text, text.Length, text.Length);

    /// <summary>The text's own view of <c>text[..length]</c>, with room for <paramref name="capacity"/> units.</summary>
    internal static MaskView Own(string text, int length, int capacity)
    {
        var v = new MaskView(capacity);
        for (var i = 0; i < length; i++)
        {
            if (char.IsHighSurrogate(text[i]) && i + 1 < length && char.IsLowSurrogate(text[i + 1]))
            {
                v.Add(text[i], i, i + 2);
                v.Add(text[i + 1], i, i + 2);
                i++;
            }
            else
            {
                v.Add(text[i], i, i + 1);
            }
        }
        return v;
    }

    internal void Add(char c, int s, int e, int t = 0)
    {
        if (count == chars.Length) Grow(count + 1);
        chars[count] = c;
        start[count] = s;
        end[count] = e;
        tok[count] = t;
        count++;
    }

    /// <summary>
    /// Runs the rules over the view as <see cref="Redactor.MaskPlain"/> runs them over text, then adds each replacement
    /// still present to <paramref name="spans"/>, in text positions: from the start of its first unit's source to the end
    /// of its last unit's. False when a pattern timed out (reported).
    /// </summary>
    internal bool TrySpans(IReadOnlyList<RedactionRule> rules, List<MaskSpan> spans)
    {
        var tokens = new List<string>(); // replacement id n is tokens[n - 1]
        var cuts = new List<(int Start, int End)>();
        var v = this;
        MaskView? spare = null;
        var text = v.Text;
        foreach (var rule in rules)
        {
            if (rule.CanSkip(text)) continue;
            cuts.Clear();
            if (!Redactor.FindCuts(rule, text, cuts)) return false;
            if (cuts.Count == 0) continue;
            // Two buffers trade places; this view is never one of them.
            var next = spare ?? new MaskView(v.count);
            next.count = 0;
            var pos = 0;
            foreach (var (a, b) in cuts)
            {
                next.CopyFrom(v, pos, a);
                tokens.Add(rule.Replacement);
                var (s, e) = (v.start[a], v.end[b - 1]);
                foreach (var c in rule.Replacement) next.Add(c, s, e, tokens.Count);
                pos = b;
            }
            next.CopyFrom(v, pos, v.count);
            spare = ReferenceEquals(v, this) ? null : v;
            v = next;
            text = v.Text;
        }
        if (tokens.Count == 0) return true;
        // A replacement a later one cut apart counts once.
        var seen = new HashSet<int>();
        for (var i = 0; i < v.count; i++)
        {
            if (v.tok[i] != 0 && seen.Add(v.tok[i])) spans.Add(new MaskSpan(v.start[i], v.end[i], tokens[v.tok[i] - 1]));
        }
        return true;
    }

    private void CopyFrom(MaskView from, int a, int b)
    {
        var n = b - a;
        if (count + n > chars.Length) Grow(count + n);
        Array.Copy(from.chars, a, chars, count, n);
        Array.Copy(from.start, a, start, count, n);
        Array.Copy(from.end, a, end, count, n);
        Array.Copy(from.tok, a, tok, count, n);
        count += n;
    }

    private void Grow(int needed)
    {
        var size = Math.Max(needed, chars.Length * 2);
        Array.Resize(ref chars, size);
        Array.Resize(ref start, size);
        Array.Resize(ref end, size);
        Array.Resize(ref tok, size);
    }
}
