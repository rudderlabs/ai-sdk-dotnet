using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using RudderStack.AI.TestKit;
using Xunit;

namespace RudderStack.AI.Tests;

public sealed partial class RedactionTests : IDisposable
{
    private const string FixtureFile = "redaction-v0.1.json";
    private const string Email = "jane.doe@example.com";
    private const string FullwidthEmail = "ｊａｎｅ＠ｅｘａｍｐｌｅ．ｃｏｍ";
    private const string InvariantChild = "RUDDERSTACK_AI_TEST_INVARIANT_CHILD";
    private readonly List<(Exception Error, ErrorInfo Info)> errors = [];
    private readonly List<string> logs = [];

    public RedactionTests()
    {
        RudderStackAI.ResetForTests();
        Warnings.Sink = logs.Add;
        DebugLog.Sink = logs.Add;
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable(DebugLog.EnvironmentVariable, null);
        RudderStackAI.ResetForTests();
    }

    public static TheoryData<string> FixtureCaseNames() => [.. FixtureLoader.Load(FixtureFile).Cases.Select(c => c.Name)];

    [Theory]
    [MemberData(nameof(FixtureCaseNames))]
    public void Redaction_Fixture(string name)
    {
        var c = FixtureLoader.Load(FixtureFile).Cases.Single(x => x.Name == name);
        if (Applicability.Check(FixtureFile, c, new OpRegistry()) is { } skip) Assert.Skip(skip.Reason);
        var repeat = c.Json.TryGetProperty("repeat", out var r) ? r.GetInt32() : 1;
        var input = Repeat(c.Json.GetProperty("input").GetString()!, repeat);
        var expectedJson = c.Json.GetProperty("expected");
        var expected = expectedJson.ValueKind == JsonValueKind.Null ? null : Repeat(expectedJson.GetString()!, repeat);

        Assert.Equal(expected, RudderStackAI.MaskText(input));
        Assert.Equal(new RedactResult(expected, Withheld: expected is null, TimedOut: false), Redactor.Apply(input, RudderStackAI.Options));
        if (Environment.GetEnvironmentVariable(InvariantChild) is { Length: > 0 } marker)
        {
            // Run by Redaction_InvariantGlobalization_StillMasksOriginalView: the runtime has no NFKC, the SDK's table folds.
            Assert.Equal("\uFF46", "\uFF46".Normalize(NormalizationForm.FormKC));
            Assert.False(UnicodeFold.RuntimeHasNfkc);
            File.AppendAllText(marker, name + "\n");
        }
    }

    [Fact]
    public void Redaction_RulesAndFormatCharacters_MatchFixture()
    {
        var root = FixtureLoader.Load(FixtureFile).Document.RootElement;
        var tokens = root.GetProperty("tokens");
        var listed = root.GetProperty("rules").EnumerateArray().Select(r => string.Join('|',
            r.GetProperty("name").GetString(),
            r.GetProperty("pattern").GetString(),
            tokens.GetProperty(r.GetProperty("token").GetString()!).GetString(),
            r.TryGetProperty("check", out var check) ? check.GetString() : "",
            r.TryGetProperty("keep_group", out var keep) && keep.GetInt32() == 1));

        Assert.Equal(listed, RedactionRules.BuiltIn.Select(r => string.Join('|', r.Name, r.Pattern.ToString(), r.Replacement, r.Check ?? "", r.Keep)));
        Assert.All(RedactionRules.BuiltIn, r => Assert.Equal(TimeSpan.FromMilliseconds(100), r.Pattern.MatchTimeout));
        Assert.Equal(root.GetProperty("format_characters").EnumerateArray().Select(e => e.GetString()), UnicodeFold.FormatCharacters);
    }

    [Fact]
    public void Redaction_SurrogatePairs_CountedAsOneCodePoint()
    {
        const string Emoji = "\U0001F600";
        var underCap = Repeat(Emoji, 31_999) + "a";
        Assert.Equal(underCap, RudderStackAI.MaskText(underCap));
        Assert.Null(RudderStackAI.MaskText(underCap + "b"));
        Assert.Null(RudderStackAI.MaskText(Repeat(Emoji, 32_001)));

        const string Sensitive = " jane@example.com";
        var head = Repeat(Emoji, 32_000 - Sensitive.Length);
        Assert.Equal(head + " [email]", RudderStackAI.MaskText(head + Sensitive));
        Assert.Null(RudderStackAI.MaskText(Emoji + head + Sensitive));
        Assert.Equal(new RedactResult(null, Withheld: true, TimedOut: false), Redactor.Apply(Emoji + head + Sensitive, RudderStackAI.Options));

        // Astral characters next to, inside and around masked values, in the text's own view and the folded one.
        var inputs = new List<string> { Emoji + Email + Emoji, "pwd=" + Emoji + Emoji, "token: " + Emoji + "ab" + Emoji, Emoji + "\u200b4111 1111 1111 1111" + Emoji };
        foreach (var c in FixtureInputs())
        {
            for (var i = 0; i <= c.Length; i += 3)
            {
                if (i < c.Length && char.IsLowSurrogate(c[i])) continue;
                inputs.Add(c[..i] + Emoji + c[i..]);
            }
        }
        foreach (var text in inputs)
        {
            var masked = RudderStackAI.MaskText(text);
            Assert.NotNull(masked);
            Assert.False(HasLoneSurrogate(masked), $"{Escape(text)} masked to {Escape(masked)}");
        }
        Assert.Equal("pwd=" + Emoji + Emoji, RudderStackAI.MaskText("pwd=" + Emoji + Emoji)); // code points, as in every SDK
        Assert.Equal("token=[secret] pwd=[secret]", RudderStackAI.MaskText("token=abcd\ud800efgh pwd=ab\udc00cd")); // a lone surrogate stays in the value
    }

    [Fact]
    public void Redaction_HookThrows_FieldDropped()
    {
        CaptureErrors();
        var thrown = new InvalidOperationException("hook bug");
        string? seen = null;
        RudderStackAI.Configure(o => o.RedactHook = s =>
        {
            seen = s;
            throw thrown;
        });

        Assert.Equal(new RedactResult(null, Withheld: true, TimedOut: false), Redactor.Apply("mail " + Email, RudderStackAI.Options));
        Assert.Equal("mail [email]", seen); // the built-ins ran first
        var (error, info) = Assert.Single(errors);
        Assert.Same(thrown, error);
        Assert.Equal(new ErrorInfo(ErrorKind.UserCallback, "redact", null), info);

        ErrorReporter.Rearm(ErrorKind.UserCallback);
        RudderStackAI.Configure(o => o.RedactHook = _ => null!);
        Assert.Equal(new RedactResult(null, Withheld: true, TimedOut: false), Redactor.Apply("hello", RudderStackAI.Options));
        Assert.Equal(2, errors.Count);
        Assert.Equal(new ErrorInfo(ErrorKind.UserCallback, "redact", null), errors[1].Info);
        Assert.Equal(ErrorKind.UserCallback, Assert.IsType<RudderStackAIException>(errors[1].Error).Kind);

        RudderStackAI.Configure(o => o.RedactHook = s => s.ToUpperInvariant());
        Assert.Equal(new RedactResult("MAIL [EMAIL]", Withheld: false, TimedOut: false), Redactor.Apply("mail " + Email, RudderStackAI.Options));
        Assert.Equal(2, errors.Count);
    }

    [Fact]
    public void Redaction_RedactOff_SendsUnmasked_MaskTextIgnoresConfig()
    {
        var calls = 0;
        RudderStackAI.Configure(o =>
        {
            o.Redact = false;
            o.RedactHook = _ =>
            {
                calls++;
                return "hook";
            };
        });
        var overCap = new string('a', 32_001) + " " + Email;

        Assert.Equal(new RedactResult("mail " + Email, Withheld: false, TimedOut: false), Redactor.Apply("mail " + Email, RudderStackAI.Options));
        Assert.Equal(new RedactResult(overCap, Withheld: false, TimedOut: false), Redactor.Apply(overCap, RudderStackAI.Options));
        Assert.Equal("mail [email]", RudderStackAI.MaskText("mail " + Email));
        RudderStackAI.Configure(o => o.Redact = true);
        Assert.Equal("mail [email]", RudderStackAI.MaskText("mail " + Email));
        Assert.Equal(0, calls);
    }

    [GeneratedRegex("(a+)+$", RegexOptions.None, matchTimeoutMilliseconds: 1)]
    private static partial Regex Catastrophic();

    [Fact]
    public void Redaction_Timeout_ReportCarriesNoInput()
    {
        RedactionRule[] slow = [new("slow", Catastrophic(), "secret")];
        // The text's own view backtracks; then only the folded view does (the zero-width spaces split the run).
        string[] texts = [Email + " " + new string('a', 40) + "!", Email + " " + Repeat("aaaa\u200b", 10) + "!"];
        CaptureErrors();
        foreach (var text in texts)
        {
            errors.Clear();
            ErrorReporter.Rearm();
            Assert.Equal(RedactionRules.TimedOut, Redactor.MaskWith(slow, text));
            var (error, info) = Assert.Single(errors);
            Assert.Equal(new ErrorInfo(ErrorKind.RedactionTimeout, "redaction pattern slow", null), info);
            var made = Assert.IsType<RudderStackAIException>(error);
            Assert.Equal(ErrorKind.RedactionTimeout, made.Kind);
            Assert.Null(made.InnerException);
            AssertCarriesNoInput(made.ToString());
        }

        // Without a hook: the warning and the debug lines name the limit only.
        Environment.SetEnvironmentVariable(DebugLog.EnvironmentVariable, "1");
        RudderStackAI.Configure(o => o.OnError = null);
        foreach (var text in texts) Assert.Equal(RedactionRules.TimedOut, Redactor.MaskWith(slow, text));
        Assert.NotEmpty(logs);
        Assert.All(logs, AssertCarriesNoInput);
        Assert.Contains(logs, l => l.Contains("redaction_timeout", StringComparison.Ordinal));

        // Timed-out text is sent as the placeholder: never unmasked, never through the hook.
        var hookCalled = false;
        RudderStackAI.Configure(o => o.RedactHook = s =>
        {
            hookCalled = true;
            return s;
        });
        Assert.Equal(new RedactResult(RedactionRules.TimedOut, Withheld: false, TimedOut: true), Redactor.Apply(texts[0], RudderStackAI.Options, slow));
        Assert.False(hookCalled);

        static void AssertCarriesNoInput(string line)
        {
            Assert.DoesNotContain(Email, line, StringComparison.Ordinal);
            Assert.DoesNotContain("aaaa", line, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void Redaction_LateMatchPastDeadline_TreatedAsTimeout()
    {
        CaptureErrors();
        // A search that finds a match, and one that finds none, each finishing past the 100 ms deadline. The regex
        // engine's own timeout never fires: only the search's deadline catches them.
        foreach (var (text, rule) in new[] { ("mail " + Email, "email"), ("call me maybe", "iban") })
        {
            errors.Clear();
            ErrorReporter.Rearm();
            RudderStackAI.Clock = TimeProvider.System;
            Assert.NotEqual(RedactionRules.TimedOut, RudderStackAI.MaskText(text));

            RudderStackAI.Clock = new SteppingClock(TimeSpan.FromMilliseconds(101));
            Assert.Equal(RedactionRules.TimedOut, RudderStackAI.MaskText(text));
            var (error, info) = Assert.Single(errors);
            Assert.Equal(new ErrorInfo(ErrorKind.RedactionTimeout, "redaction pattern " + rule, null), info);
            Assert.Equal(ErrorKind.RedactionTimeout, Assert.IsType<RudderStackAIException>(error).Kind);
        }

        RudderStackAI.Clock = new SteppingClock(TimeSpan.FromMilliseconds(100)); // at the deadline: on time
        Assert.Equal("mail [email]", RudderStackAI.MaskText("mail " + Email));
    }

    [Fact]
    public void Redaction_PrefilteredRules_EqualFullScan()
    {
        RedactionRule[] fullScan = [.. RedactionRules.BuiltIn.Select(r => r with { Needs = [] })];
        var skipped = new HashSet<string>();
        var matched = new HashSet<string>();
        var texts = Corpus();
        foreach (var text in texts)
        {
            // The whole engine: what the prefilter skips changes nothing.
            var prefiltered = Redactor.MaskWith(RedactionRules.BuiltIn, text);
            var scanned = Redactor.MaskWith(fullScan, text);
            Assert.True(prefiltered == scanned || Inconclusive(prefiltered, scanned), $"{Escape(text)}: prefiltered {Escape(prefiltered)}, full scan {Escape(scanned)}");

            // Each rule alone: a text without its literals has no match, in the text and in its folded view.
            foreach (var view in new[] { text, UnicodeFold.FoldedView(text)?.Text })
            {
                if (view is null) continue;
                foreach (var rule in RedactionRules.BuiltIn)
                {
                    var hit = rule.Pattern.IsMatch(view);
                    if (hit) matched.Add(rule.Name);
                    if (!rule.CanSkip(view)) continue;
                    skipped.Add(rule.Name);
                    Assert.False(hit, $"{rule.Name} skips {Escape(view)}, which it matches");
                }
            }
        }
        Assert.True(texts.Count > 10_000);
        Assert.Equal(RedactionRules.BuiltIn.Select(r => r.Name).Order(), matched.Order());
        Assert.Equal(RedactionRules.BuiltIn.Where(r => r.Needs.Length > 0).Select(r => r.Name).Order(), skipped.Order());
    }

    [Fact]
    public void Redaction_RuleWithoutLiteral_NeverSkipped()
    {
        var withoutLiteral = RedactionRules.BuiltIn.Where(r => r.Needs.Length == 0).ToList();
        Assert.Equal(["iban", "card", "phone", "card_trailing_group"], withoutLiteral.Select(r => r.Name));
        foreach (var text in Corpus().Prepend("").Prepend("plain words only"))
        {
            Assert.All(withoutLiteral, r => Assert.False(r.CanSkip(text), $"{r.Name} skips {Escape(text)}"));
        }

        // Values only these rules catch, in text that holds none of the other rules' literals.
        Assert.Equal("IBAN [iban] ok", RudderStackAI.MaskText("IBAN GB82 WEST 1234 5698 7654 32 ok"));
        Assert.Equal("Card [card] ok", RudderStackAI.MaskText("Card 4111 1111 1111 1111 ok"));
        Assert.Equal("Call [phone] ok", RudderStackAI.MaskText("Call (415) 555 0100 ok"));
        Assert.Equal("Card [card] ok", RudderStackAI.MaskText("Card 4111 1111 1111 1111 12 ok"));
    }

    [Fact]
    public async Task Redaction_InvariantGlobalization_StillMasksOriginalView()
    {
        const string Text = "mail " + Email + ", " + FullwidthEmail + ", 4111\u200b1111 1111 1111, card \u00E94111 1111 1111 1111";

        // Whatever the fold returns, nothing the text's own view masks is sent: no folding, or tables that drop or
        // garble every non-ASCII character. The last one hides the second card from the folded view.
        CaptureErrors();
        foreach (var fold in new Func<string, string>[] { s => s, _ => "", _ => "\uFFFD@x", s => s + "\u200b4111" })
        {
            UnicodeFold.Normalizer = fold;
            var own = new List<MaskSpan>();
            Assert.True(MaskView.Own(Text).TrySpans(RedactionRules.BuiltIn, own));
            var all = Spans(RedactionRules.BuiltIn, Text)!;
            var covered = Covered(all);
            Assert.All(Covered(own), p => Assert.Contains(p, covered));
            var masked = RudderStackAI.MaskText(Text);
            Assert.Equal(Redactor.ApplySpans(Text, all), masked);
            Assert.StartsWith("mail [email], ", masked, StringComparison.Ordinal);
            Assert.EndsWith(", card \u00E9[card]", masked, StringComparison.Ordinal);
        }
        UnicodeFold.Normalizer = s => s;
        Assert.Equal("mail [email], " + FullwidthEmail + ", [card], card \u00E9[card]", RudderStackAI.MaskText(Text));
        Assert.Empty(errors);

        // Under invariant globalization string.Normalize returns its input; the fold still applies NFKC, from the SDK's
        // own table. Every fixture case runs there in a child test process, which lists each case it passed.
        var applicable = FixtureLoader.Load(FixtureFile).Cases.Where(c => Applicability.Check(FixtureFile, c, new OpRegistry()) is null).Select(c => c.Name);
        var marker = Path.GetTempFileName();
        try
        {
            var (exit, output) = await RunInvariantChildAsync(marker);
            Assert.True(exit == 0, $"invariant-globalization run exited {exit}:\n{output}");
            Assert.Equal(applicable.Order(), File.ReadAllLines(marker).Order());
        }
        finally
        {
            File.Delete(marker);
        }
    }

    [Fact]
    public void Redaction_FoldFailure_MasksOriginalAndReports()
    {
        CaptureErrors();
        var failure = new InvalidOperationException("normalization unavailable");
        UnicodeFold.Normalizer = _ => throw failure;
        const string Text = "mail " + Email + " or " + FullwidthEmail;

        Assert.Equal("mail [email] or " + FullwidthEmail, RudderStackAI.MaskText(Text));
        var (error, info) = Assert.Single(errors);
        Assert.Same(failure, error);
        Assert.Equal(new ErrorInfo(ErrorKind.Internal, "redaction fold", null), info);
        Assert.Equal(new RedactResult("mail [email] or " + FullwidthEmail, Withheld: false, TimedOut: false), Redactor.Apply(Text, RudderStackAI.Options));

        // A code point the runtime rejects (U+FFFE) folds to itself: no failure, nothing reported.
        UnicodeFold.Normalizer = UnicodeFold.DefaultNormalizer;
        errors.Clear();
        ErrorReporter.Rearm();
        Assert.Equal("\uFFFE [email] [email]", RudderStackAI.MaskText("\uFFFE " + Email + " " + FullwidthEmail));
        Assert.Empty(errors);
    }

    [GeneratedRegex("(?<![A-Za-z0-9])[A-Z][0-9]{8}(?![A-Za-z0-9])", RegexOptions.None, matchTimeoutMilliseconds: 100)]
    private static partial Regex DocumentNumber();

    [GeneratedRegex("[0-9a-z]+", RegexOptions.None, matchTimeoutMilliseconds: 100)]
    private static partial Regex Alphanumerics();

    [Fact]
    public void Redaction_NewRuleAppended_EarlierOutputsUnchanged()
    {
        // Ambiguous values are masked: a 13-digit card with a short last group before an expiry.
        Assert.Equal("Visa [card]/27", RudderStackAI.MaskText("Visa 4222 2222 2222 2/27"));

        var baseRuns = Corpus()
            .Select(text => (Text: text, Spans: Spans(RedactionRules.BuiltIn, text), Output: Redactor.MaskWith(RedactionRules.BuiltIn, text)!))
            .Where(run => run.Spans is not null && !Inconclusive(run.Output))
            .ToList();
        // A realistic rule and one that also matches inside the earlier rules' tokens.
        foreach (var added in new RedactionRule[] { new("document_number", DocumentNumber(), "secret"), new("alphanumerics", Alphanumerics(), "secret") })
        {
            RedactionRule[] candidate = [.. RedactionRules.BuiltIn, added];
            var changed = 0;
            foreach (var (text, baseSpans, baseOutput) in baseRuns)
            {
                var candidateSpans = Spans(candidate, text);
                var candidateOutput = Redactor.MaskWith(candidate, text);
                if (candidateSpans is null || Inconclusive(candidateOutput)) continue;
                var after = Covered(candidateSpans);
                var lost = Covered(baseSpans!).Where(p => !after.Contains(p)).ToList();
                Assert.True(lost.Count == 0, $"{added.Name}: {Escape(text)} unmasks positions {string.Join(',', lost)}");

                if (candidateOutput != baseOutput) changed++;
                if (UnicodeFold.FoldedView(text) is null && Redactor.MaskWith([added], baseOutput) is { } rerun && !Inconclusive(rerun))
                {
                    // Rules run in order: the earlier rules' output is exactly what the base sends.
                    Assert.Equal(rerun, candidateOutput);
                }
            }
            Assert.True(changed > 0, added.Name + " never matched");
        }
    }

    [Fact]
    public void Redaction_FoldedVariants_KeepOwnViewMasks()
    {
        var count = 0;
        foreach (var input in FixtureInputs())
        {
            foreach (var v in Variants(input))
            {
                count++;
                var own = new List<MaskSpan>();
                var plain = Redactor.MaskPlain(RedactionRules.BuiltIn, v);
                var all = Spans(RedactionRules.BuiltIn, v);
                var masked = Redactor.MaskWith(RedactionRules.BuiltIn, v);
                if (!MaskView.Own(v).TrySpans(RedactionRules.BuiltIn, own) || plain is null || all is null || Inconclusive(masked)) continue;
                Assert.Equal(plain, Redactor.ApplySpans(v, own));
                var covered = Covered(all);
                var left = Covered(own).Where(p => !covered.Contains(p)).ToList();
                Assert.True(left.Count == 0, $"{Escape(v)}: own-view positions {string.Join(',', left)} left unmasked");
                Assert.Equal(Redactor.ApplySpans(v, all), masked);
            }
        }
        Assert.True(count > 20_000, count + " variants");
    }

    [Fact]
    public void Redaction_AdversarialInputAtTheCap_NeverTimesOut()
    {
        var adversarial = new Dictionary<string, string>
        {
            ["word"] = new('a', 32_000),
            ["digits"] = new('7', 32_000),
            ["dotted"] = Repeat("a.", 16_000),
            ["hexColons"] = Repeat("a:", 16_000),
            ["longDomain"] = "a@" + Repeat("a.", 15_999),
            ["manyAts"] = Repeat("a@", 16_000),
            ["dashedDigits"] = Repeat("1-", 16_000),
            ["spacedDigits"] = Repeat("1 ", 16_000),
            ["urlish"] = "x://" + new string('a', 31_996),
            ["keyish"] = "token=" + new string('a', 31_994),
            ["upper"] = Repeat("AB12", 8_000),
            ["pemBegins"] = Repeat("-----BEGIN " + "PRIVATE KEY-----", 1_185),
            ["dashes"] = new('-', 32_000),
            ["fullwidthDigits"] = Repeat("７", 32_000),
            ["zeroWidthDigits"] = Repeat("7\u200b", 16_000),
        };
        CaptureErrors();
        foreach (var (name, text) in adversarial)
        {
            var masked = RudderStackAI.MaskText(text);
            Assert.True(masked is not null && masked != RedactionRules.TimedOut, name + " timed out or was withheld");
        }
        Assert.Empty(errors);
    }

    [Fact]
    public void Redaction_FoldCache_StaysBounded()
    {
        // Distinct astral code points (CJK Extension B), each followed by a format character so the text folds.
        var text = new StringBuilder();
        for (var cp = 0x20000; cp < 0x20000 + UnicodeFold.CacheMax + 500; cp++) text.Append(char.ConvertFromUtf32(cp)).Append('\u200b');
        for (var i = 0; i < text.Length; i += 30_000) RudderStackAI.MaskText(text.ToString(i, Math.Min(30_000, text.Length - i)));

        Assert.True(UnicodeFold.CacheCount <= UnicodeFold.CacheMax, UnicodeFold.CacheCount + " cached folds");
        Assert.True(UnicodeFold.CacheCount >= UnicodeFold.CacheMax / 2, UnicodeFold.CacheCount + " cached folds");
        Assert.Equal("\U00020000\u200b[card]", RudderStackAI.MaskText("\U00020000\u200b4111 1111 1111 1111"));
    }

    // --- helpers

    private void CaptureErrors() => RudderStackAI.Configure(o => o.OnError = (e, i) => errors.Add((e, i)));

    private static string Repeat(string s, int n) => new StringBuilder(s.Length * n).Insert(0, s, n).ToString();

    private static bool HasLoneSurrogate(string s)
    {
        for (var i = 0; i < s.Length; i++)
        {
            if (char.IsHighSurrogate(s[i]) && i + 1 < s.Length && char.IsLowSurrogate(s[i + 1])) i++;
            else if (char.IsSurrogate(s[i])) return true;
        }
        return false;
    }

    private static string Escape(string? s) => s is null ? "null" : JsonSerializer.Serialize(s);

    private static List<string> FixtureInputs() =>
        [.. FixtureLoader.Load(FixtureFile).Cases.Where(c => !c.Json.TryGetProperty("repeat", out _)).Select(c => c.Json.GetProperty("input").GetString()!)];

    // The input, then a format character before every code point, and each printable ASCII character (or space) in
    // its fullwidth form.
    private static IEnumerable<string> Variants(string input)
    {
        string[] inserts = ["\u200B", "\u00AD", "\uFEFF", "\U000E0020"];
        yield return input;
        var cps = input.EnumerateRunes().Select(r => r.ToString()).ToArray();
        for (var i = 0; i <= cps.Length; i++)
        {
            var head = string.Concat(cps[..i]);
            var tail = string.Concat(cps[i..]);
            foreach (var ins in inserts) yield return head + ins + tail;
            if (i == cps.Length) continue;
            var rest = string.Concat(cps[(i + 1)..]);
            var c = cps[i][0];
            if (cps[i].Length == 1 && c >= 0x21 && c <= 0x7E) yield return head + (char)(c + 0xFEE0) + rest;
            else if (cps[i] == " ") yield return head + "\u3000" + rest;
        }
    }

    // Every replacement of both views, merged, in text positions; null when a pattern timed out.
    private static List<MaskSpan>? Spans(IReadOnlyList<RedactionRule> rules, string text)
    {
        var own = new List<MaskSpan>();
        if (!MaskView.Own(text).TrySpans(rules, own)) return null;
        if (UnicodeFold.FoldedView(text) is not { } view) return own;
        var folded = new List<MaskSpan>();
        if (!view.TrySpans(rules, folded)) return null;
        return folded.Count == 0 ? own : Redactor.Merge(own, folded);
    }

    // A timeout proves nothing either way: it depends on the machine's load (Go mask_reference_test.go).
    private static bool Inconclusive(params string?[] outputs) => outputs.Contains(RedactionRules.TimedOut);

    private static HashSet<int> Covered(IEnumerable<MaskSpan> spans)
    {
        var set = new HashSet<int>();
        foreach (var s in spans)
        {
            for (var p = s.Start; p < s.End; p++) set.Add(p);
        }
        return set;
    }

    // Fake keys are split so secret scanners skip them.
    private static readonly string[] Fragments =
    [
        "jane.doe@example.com", "a@b.co", "josé@exämple.com", "x@y", "@", "a.b@c.d.ef", "%+_-@",
        "192.168.0.1", "256.1.1.1", "1.2.3.4.5", "10.0.0", "0.0.0.0", "1.2.3.4.",
        "fe80::1", "2001:db8::ff00:42:8329", "::", ":::", "a:b:c", "1:2:3:4:5:6:7:8", "abcde:1::", "12:30",
        "4111 1111 1111 1111", "4111-1111-1111-1111", "4111111111111111", "4111 1111 1111 1111 12/27", "4222 2222 2222 2/27", "79927398713",
        "+1 415 555 0100", "(415) 555-0100", "415.555.0100", "07911 123456", "+44 (20) 7946 0958", "415-555-0100", "555 0100",
        "123-45-6789", "123-45-6789-", "666-12-3456", "900-12-3456", "123-00-6789", "1234-56-7890",
        "GB82 WEST 1234 5698 7654 32", "DE89370400440532013000", "GB82WEST12345698765432", "XX00 0000",
        "sk-" + "abcdefghijklmnop1234", "sk-short", "sk_live_" + "abcdefghij12", "rk_test_" + "ABCDEFGHIJKL", "task_live_x",
        "AIza" + "SyA1234567890abcdefghijklmnopqrstuv", "ya29." + "abcdefghijklmnopqrstu", "xox" + "b-1234567890-abc", "xoxz-1",
        "ghp_" + "abcdefghijklmnopqrstuvwxyz", "gho_" + "ABCDEFGHIJKLMNOPQRST", "though_", "AKIA" + "ABCDEFGHIJKLMNOP", "ASIA" + "ABCDEFGHIJKLMNOP", "AKIA12",
        "eyJhbGciOi.eyJzdWIiOi.sig", "eyJ", "Bearer " + "abcdefghijklmnop1234", "bearer\t" + "abcdefghijklmnopq==", "nearer", "Bearer short",
        "https://user:" + "pass@host", "postgres://u:" + "p@h/db", "1http://a:b@c", "x://:p@h", "://", "s3+x.y-z://u:" + "pw@h",
        "api_key=" + "abcd1234", "API-KEY: 'secret'", "Password : \"hunter22\"", "token=" + "abcd", "pwd:xyz1", "client_secret = " + "abcdef",
        "ApI_kEy:\t\"zzzz\"", "secret-key=1234", "access_token'=" + "abcdefg", "AUTHTOKEN: qwerty", "passwd=", "my_token=abcd", "\"token\": \"abcdefgh\"",
        "-----BEGIN RSA " + "PRIVATE KEY-----\nMIIabc-def\n-----END RSA " + "PRIVATE KEY-----", "-----BEGIN " + "PRIVATE KEY-----abc", "------BEGIN " + "PRIVATE KEY-----", "-----BEGIN",
        "xox" + "p-1234567890-abcdef", "xox" + "a-2-abcdefghij", "xox" + "s-1234567890", "xox" + "r-abcdefghij1", "xoxo-1234567890",
        "ghu_" + "abcdefghijklmnopqrstuv", "ghs_" + "ABCDEFGHIJKLMNOPQRSTUV", "ghr_" + "0123456789abcdefghij", "sk_test_" + "abcdefghij12", "rk_live_" + "ABCDEFGHIJ12",
        "eyJ" + "zdWIiOiIxIn0.eyJ" + "pYXQiOjF9.abc_-", "eyJa.eyJb.c",
        "token\t= " + "hunter2hunter2", "pwd \t:\t'abcd1234'", "Passwd\t=\t\"abcd\"", "client-secret :abcd", "API_KEY\t\t: x1y2z3",
        ".415 555 0100", "(415)555-0100", "+44.20.7946.0958", "x%y@ex.com", "\uD7FF@ex.com", "\u00BF@ex.com",
        "[", "]", "[secret]", "[email]", "[phone]", "[card]", "[ip]",
        "Where is my order? ", "Thanks. ", "Your order ships tomorrow. ", "我的订单在哪里？", "谢谢（再次）。", "👩\u200d💻👍🏽 ",
        " ", "  ", "\t", "\n", "\r\n", "-", ".", ":", "=", "_", "+", "(", ")", "/", "'", "\"", ",", ";", "&", "@", "#",
        "0", "7", "42", "123", "4567", "99999", "A", "Z", "e", "x", "AB", "gh", "k_", "IA",
        "é", "ü", "À", "¿", "\u00C0", "\uD7FF", "\uE000", "我", "？", "４", "１２３", "＠", "．", "：", "－", "ａ", "Ｂ",
        "\u200B", "\u00AD", "\uFEFF", "\U000E0020", "\u2060", "\uD83D", "\uDE00", "\uFFFE", "\uFFFD", "\u00A0", "ﬀ", "\U0001F600",
    ];

    private static List<string>? corpus;

    // Fixture inputs, then 15,000 texts of fragments, some mutated: deleted, inserted or replaced characters, case.
    private static List<string> Corpus()
    {
        if (corpus is not null) return corpus;
        var rng = new Random(6932);
        string Pick() => Fragments[rng.Next(Fragments.Length)];
        string Mutate(string s)
        {
            if (s.Length == 0) return s;
            var i = rng.Next(s.Length);
            return rng.Next(5) switch
            {
                0 => s.Remove(i, 1),
                1 => s.Insert(i, Pick()),
                2 => s[..i] + "0123456789-. :@_AaZz"[rng.Next(20)] + s[(i + 1)..],
                3 => s.ToUpperInvariant(),
                _ => s.ToLowerInvariant(),
            };
        }
        var texts = FixtureInputs();
        for (var n = 0; n < 15_000; n++)
        {
            var b = new StringBuilder();
            var count = rng.Next(50) == 0 ? 50 + rng.Next(150) : 1 + rng.Next(10);
            for (var k = 0; k < count; k++) b.Append(rng.Next(4) == 0 ? Mutate(Pick()) : Pick());
            texts.Add(b.ToString());
        }
        return corpus = texts;
    }

    // Runs the fixture theory in a child test process with DOTNET_SYSTEM_GLOBALIZATION_INVARIANT=1; each case it passes
    // appends its name to `marker`.
    private static async Task<(int Exit, string Output)> RunInvariantChildAsync(string marker)
    {
        var host = Environment.ProcessPath!;
        var start = new ProcessStartInfo(host) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        if (Path.GetFileNameWithoutExtension(host) == "dotnet")
        {
            start.ArgumentList.Add("exec");
            start.ArgumentList.Add(typeof(RedactionTests).Assembly.Location);
        }
        // xUnit's own in-process runner: the test binary runs it when started without Microsoft.Testing.Platform.
        start.ArgumentList.Add("-noColor");
        start.ArgumentList.Add("-method");
        start.ArgumentList.Add($"{typeof(RedactionTests).FullName}.{nameof(Redaction_Fixture)}");
        start.Environment["DOTNET_SYSTEM_GLOBALIZATION_INVARIANT"] = "1";
        start.Environment[InvariantChild] = marker;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromMinutes(2));
        using var child = Process.Start(start)!;
        var stdout = child.StandardOutput.ReadToEndAsync(timeout.Token);
        var stderr = child.StandardError.ReadToEndAsync(timeout.Token);
        try
        {
            await child.WaitForExitAsync(timeout.Token);
        }
        catch (OperationCanceledException)
        {
            child.Kill(entireProcessTree: true);
            return (-1, "timed out");
        }
        return (child.ExitCode, await stdout + await stderr);
    }

    // Each reading is `step` after the last, so every search looks as slow as `step`.
    private sealed class SteppingClock(TimeSpan step) : TimeProvider
    {
        private long now;

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override long GetTimestamp() => Interlocked.Add(ref now, step.Ticks);
    }
}
