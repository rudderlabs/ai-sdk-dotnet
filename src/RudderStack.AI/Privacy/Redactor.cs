using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace RudderStack.AI;

/// <summary>How one opt-in text field is sent.</summary>
/// <param name="Text">The text to send; <see langword="null"/> when withheld.</param>
/// <param name="Withheld">The field is dropped: over the size cap, the hook failed, or masking failed.</param>
/// <param name="TimedOut">A pattern ran out of time: <paramref name="Text"/> is <see cref="RedactionRules.TimedOut"/>.</param>
internal readonly record struct RedactResult(string? Text, bool Withheld, bool TimedOut);

/// <summary>A replaced range <c>[Start, End)</c> of the text and its token.</summary>
internal readonly record struct MaskSpan(int Start, int End, string Token);

/// <summary>
/// Masks opt-in text: the built-in rules, then the redact hook (Node.js <c>redact.ts</c>). The rules run over the text
/// and, when it folds, over its folded view (<see cref="UnicodeFold"/>): the spans of both views are united, so values
/// split by invisible characters or written in fullwidth forms are masked, nothing the text's own view masks is lost, and
/// the rest of the text is sent as written.
/// </summary>
internal static class Redactor
{
    /// <summary>Text longer than this, in code points, is withheld rather than masked.</summary>
    internal const int MaxMaskedCodePoints = 32_000;

    private static readonly RedactResult Withheld = new(null, Withheld: true, TimedOut: false);

    /// <summary>One opt-in text field per <paramref name="o"/>: as written, masked, or withheld; never unmasked when masking is on.</summary>
    internal static RedactResult Apply(string text, AIOptions o) => Apply(text, o, RedactionRules.BuiltIn);

    internal static RedactResult Apply(string text, AIOptions o, IReadOnlyList<RedactionRule> rules)
    {
        if (!o.Redact) return new(text, Withheld: false, TimedOut: false);
        if (TooLong(text))
        {
            DebugLog.Write("text over the masking size cap; dropping the text field");
            return Withheld;
        }
        var masked = Mask(rules, text, out var timedOut);
        if (masked is null) return Withheld;
        if (timedOut || o.RedactHook is not { } hook) return new(masked, Withheld: false, timedOut);
        try
        {
            if (hook(masked) is { } result) return new(result, Withheld: false, TimedOut: false);
            ErrorReporter.Report(ErrorKind.UserCallback, "redact", new RudderStackAIException(ErrorKind.UserCallback, "the redact hook returned null"));
        }
        catch (Exception ex)
        {
            ErrorReporter.Report(ErrorKind.UserCallback, "redact", ex);
        }
        return Withheld;
    }

    /// <summary>Whether <paramref name="text"/> is over <see cref="MaxMaskedCodePoints"/> code points; a lone surrogate counts as one.</summary>
    internal static bool TooLong(string text)
    {
        if (text.Length <= MaxMaskedCodePoints) return false;
        var n = 0;
        foreach (var _ in text.EnumerateRunes())
        {
            if (++n > MaxMaskedCodePoints) return true;
        }
        return false;
    }

    /// <summary>
    /// <paramref name="text"/> masked by <paramref name="rules"/>; <see cref="RedactionRules.TimedOut"/> when a pattern ran
    /// out of time; <see langword="null"/> when masking failed. Both failures are reported.
    /// </summary>
    internal static string? MaskWith(IReadOnlyList<RedactionRule> rules, string text) => Mask(rules, text, out _);

    private static string? Mask(IReadOnlyList<RedactionRule> rules, string text, out bool timedOut)
    {
        timedOut = false;
        try
        {
            if (MaskViews(rules, text) is { } masked) return masked;
            timedOut = true;
            return RedactionRules.TimedOut;
        }
        catch (Exception ex)
        {
            // The caller withholds the text: never sent unmasked.
            ErrorReporter.Report(ErrorKind.Internal, "redaction", ex);
            return null;
        }
    }

    // Null when a pattern timed out (reported).
    private static string? MaskViews(IReadOnlyList<RedactionRule> rules, string text)
    {
        MaskView? folded;
        try
        {
            folded = UnicodeFold.FoldedView(text);
        }
        catch (Exception ex)
        {
            // The runtime's normalization failed; the text's own view is still masked.
            ErrorReporter.Report(ErrorKind.Internal, "redaction fold", ex);
            folded = null;
        }
        if (folded is null) return MaskPlain(rules, text);
        var foldSpans = new List<MaskSpan>();
        if (!folded.TrySpans(rules, foldSpans)) return null;
        if (foldSpans.Count == 0) return MaskPlain(rules, text);
        var ownSpans = new List<MaskSpan>();
        if (!MaskView.Own(text).TrySpans(rules, ownSpans)) return null;
        return ApplySpans(text, Merge(ownSpans, foldSpans));
    }

    /// <summary>Each rule replaces its matches in the previous rule's output; <see langword="null"/> when a pattern timed out (reported).</summary>
    internal static string? MaskPlain(IReadOnlyList<RedactionRule> rules, string text)
    {
        var cur = text;
        var cuts = new List<(int Start, int End)>();
        foreach (var rule in rules)
        {
            if (rule.CanSkip(cur)) continue;
            cuts.Clear();
            if (!FindCuts(rule, cur, cuts)) return null;
            if (cuts.Count == 0) continue;
            var b = new StringBuilder(cur.Length);
            var pos = 0;
            foreach (var (start, end) in cuts)
            {
                b.Append(cur, pos, start - pos).Append(rule.Replacement);
                pos = end;
            }
            cur = b.Append(cur, pos, cur.Length - pos).ToString();
        }
        return cur;
    }

    /// <summary>
    /// Adds the ranges <paramref name="rule"/> replaces in <paramref name="text"/>: its matches, left to right without
    /// overlaps, that pass its check, each less its kept group. Each search for the next match gets the pattern's timeout
    /// as one budget for all the starts it tries; a search that ends past it times out, with a match or without. False when
    /// one did (reported, naming the limit only: the regex's own exception holds the whole text).
    /// </summary>
    internal static bool FindCuts(RedactionRule rule, string text, List<(int Start, int End)> cuts)
    {
        var budget = rule.Pattern.MatchTimeout;
        var clock = RudderStackAI.Clock;
        for (var at = 0; at <= text.Length;)
        {
            var searching = clock.GetTimestamp();
            Match m;
            try
            {
                m = rule.Pattern.Match(text, at);
            }
            catch (RegexMatchTimeoutException)
            {
                return TimedOut(rule, budget);
            }
            if (clock.GetElapsedTime(searching) > budget) return TimedOut(rule, budget);
            if (!m.Success) break;
            var start = rule.Keep ? m.Index + m.Groups[1].Length : m.Index;
            var end = m.Index + m.Length;
            if (rule.Validate is not { } check || check(text.AsSpan(start, end - start))) cuts.Add((start, end));
            at = m.Length > 0 ? end : end + 1;
        }
        return true;
    }

    private static bool TimedOut(RedactionRule rule, TimeSpan budget)
    {
        var limit = budget.TotalMilliseconds.ToString(CultureInfo.InvariantCulture);
        ErrorReporter.Report(ErrorKind.RedactionTimeout, "redaction pattern " + rule.Name,
            new RudderStackAIException(ErrorKind.RedactionTimeout, $"redaction pattern {rule.Name}: match timeout after {limit} ms"));
        return false;
    }

    /// <summary>
    /// Unites the text's own spans with its folded view's: overlapping spans become one, which takes the token of the
    /// part that starts first (ties: the one that ends last, then the text's own view).
    /// </summary>
    internal static List<MaskSpan> Merge(List<MaskSpan> own, List<MaskSpan> folded)
    {
        var parts = new List<(MaskSpan Span, int Order)>(own.Count + folded.Count);
        foreach (var s in own) parts.Add((s, parts.Count));
        foreach (var s in folded) parts.Add((s, parts.Count));
        parts.Sort((x, y) =>
            x.Span.Start != y.Span.Start ? x.Span.Start.CompareTo(y.Span.Start)
            : x.Span.End != y.Span.End ? y.Span.End.CompareTo(x.Span.End)
            : x.Order.CompareTo(y.Order));
        var merged = new List<MaskSpan>(parts.Count);
        foreach (var (span, _) in parts)
        {
            if (merged.Count == 0 || span.Start >= merged[^1].End) merged.Add(span);
            else if (span.End > merged[^1].End) merged[^1] = merged[^1] with { End = span.End };
        }
        return merged;
    }

    /// <summary>The text with each span, in order and without overlaps, replaced by its token.</summary>
    internal static string ApplySpans(string text, IReadOnlyList<MaskSpan> spans)
    {
        var b = new StringBuilder(text.Length);
        var pos = 0;
        foreach (var s in spans)
        {
            b.Append(text, pos, s.Start - pos).Append(s.Token);
            pos = s.End;
        }
        return b.Append(text, pos, text.Length - pos).ToString();
    }
}
