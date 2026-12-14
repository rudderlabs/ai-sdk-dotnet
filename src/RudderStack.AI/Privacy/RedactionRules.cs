using System.Buffers;
using System.Text.RegularExpressions;

namespace RudderStack.AI;

/// <summary>A validation a rule's match must pass before it is replaced.</summary>
internal delegate bool MatchCheck(ReadOnlySpan<char> match);

/// <summary>One masking rule, as <c>rules</c> of <c>spec/fixtures/redaction-v0.1.json</c> lists it.</summary>
/// <param name="Name">The rule's name in the fixture.</param>
/// <param name="Pattern">The rule's pattern; its <see cref="Regex.MatchTimeout"/> is each search's time budget.</param>
/// <param name="Token">The token's name: a match becomes <c>[Token]</c>.</param>
/// <param name="Check">The validation a match must pass (the fixture's <c>check</c>), or <see langword="null"/>.</param>
/// <param name="Keep">Only the text after capture group 1 is replaced (the fixture's <c>keep_group: 1</c>).</param>
internal sealed record RedactionRule(string Name, Regex Pattern, string Token, string? Check = null, bool Keep = false)
{
    /// <summary>Literals every match holds at least one of, so a text without any skips the rule. Empty: never skipped.</summary>
    internal string[] Needs { get; init; } = [];

    /// <summary>What a match is replaced with.</summary>
    internal string Replacement { get; } = "[" + Token + "]";

    internal MatchCheck? Validate { get; } = RedactionRules.CheckNamed(Check);

    /// <summary>Whether <paramref name="text"/> holds none of <see cref="Needs"/>, so the rule cannot match it.</summary>
    internal bool CanSkip(string text)
    {
        if (Needs.Length == 0) return false;
        foreach (var literal in Needs)
        {
            if (text.Contains(literal, StringComparison.Ordinal)) return false;
        }
        return true;
    }
}

/// <summary>
/// The built-in rules, applied in this order, each over the previous one's output (Node.js <c>redact.ts</c>). The patterns
/// are the fixture's, as Go's <c>redact.go</c> compiles them for regexp2: no flags, <c>\b</c>, <c>\d</c> or <c>\w</c>,
/// so .NET, Node.js and Python read them alike. Every rule starts a match only where its lookbehind says a token begins,
/// so masking stays linear.
/// </summary>
internal static partial class RedactionRules
{
    /// <summary>Sent in place of a text whose masking ran out of time: never the text unmasked. Identical in every SDK.</summary>
    internal const string TimedOut = "[redaction timed out]";

    private const int MatchTimeoutMilliseconds = 100;

    // Needs: literals (rare characters first) of which every match holds one (Node.js NEEDS); rules without one have none.
    internal static readonly IReadOnlyList<RedactionRule> BuiltIn =
    [
        // The body stops at the next `-----`, so an unterminated key is masked to there and never rescanned.
        new("pem_private_key", PemPrivateKey(), "secret") { Needs = ["-----BEGIN"] },
        new("bearer", Bearer(), "secret") { Needs = ["Bearer", "bearer"] },
        new("jwt", Jwt(), "secret") { Needs = ["J"] },
        new("openai_anthropic_key", OpenAIAnthropicKey(), "secret") { Needs = ["-"] },
        new("stripe_key", StripeKey(), "secret") { Needs = ["_live_", "_test_"] },
        new("google_api_key", GoogleApiKey(), "secret") { Needs = ["AIza"] },
        new("google_oauth_token", GoogleOAuthToken(), "secret") { Needs = ["ya29."] },
        new("slack_token", SlackToken(), "secret") { Needs = ["xox"] },
        new("github_token", GitHubToken(), "secret") { Needs = ["_"] },
        new("aws_access_key", AwsAccessKey(), "secret") { Needs = ["IA"] },
        new("url_password", UrlPassword(), "secret", Keep: true) { Needs = ["://"] },
        new("key_value_secret", KeyValueSecret(), "secret", Keep: true) { Needs = [":", "="] },
        new("email", Email(), "email") { Needs = ["@"] },
        new("ipv4", IPv4(), "ip") { Needs = ["."] },
        new("ipv6", IPv6(), "ip", "ipv6") { Needs = [":"] },
        new("iban", Iban(), "iban", "iban"),
        new("us_ssn", UsSsn(), "ssn", "ssn") { Needs = ["-"] },
        new("card", Card(), "card", "luhn"),
        new("phone", Phone(), "phone", "phone"),
        // Runs after phone and card, so it only takes an SSN with a lone trailing hyphen they did not take.
        new("us_ssn_trailing_hyphen", UsSsnTrailingHyphen(), "ssn", "ssn") { Needs = ["-"] },
        // Runs last, so a number the phone rule took keeps [phone]; a card's short last group is masked with it.
        new("card_trailing_group", Card(), "card", "card_trailing_group"),
        // AI provider keys added after the rules above, so nothing those rules mask changes.
        new("groq_api_key", GroqApiKey(), "secret") { Needs = ["gsk_"] },
        new("xai_api_key", XaiApiKey(), "secret") { Needs = ["xai-"] },
        new("huggingface_token", HuggingFaceToken(), "secret") { Needs = ["hf_"] },
        // The key rules above, after one '_' that follows none of [A-Za-z0-9_-] (a key in Markdown emphasis).
        // Last, so nothing the rules above mask changes.
        new("key_after_underscore", KeyAfterUnderscore(), "secret") { Needs = ["_"] },
    ];

    [GeneratedRegex("""-----BEGIN[A-Z0-9 ]*PRIVATE KEY-----(?:[^-]|-(?!----))*(?:-----END[A-Z0-9 ]*PRIVATE KEY-----)?""", RegexOptions.None, MatchTimeoutMilliseconds)]
    private static partial Regex PemPrivateKey();

    [GeneratedRegex("""(?<![A-Za-z0-9_-])[Bb]earer[ \t]+[A-Za-z0-9._~+/-]{16,}=*""", RegexOptions.None, MatchTimeoutMilliseconds)]
    private static partial Regex Bearer();

    [GeneratedRegex("""(?<![A-Za-z0-9_-])eyJ[A-Za-z0-9_-]+\.eyJ[A-Za-z0-9_-]+\.[A-Za-z0-9_-]+""", RegexOptions.None, MatchTimeoutMilliseconds)]
    private static partial Regex Jwt();

    [GeneratedRegex("""(?<![A-Za-z0-9_-])sk-[A-Za-z0-9_-]{16,}""", RegexOptions.None, MatchTimeoutMilliseconds)]
    private static partial Regex OpenAIAnthropicKey();

    [GeneratedRegex("""(?<![A-Za-z0-9_-])(?:sk|rk)_(?:live|test)_[A-Za-z0-9]{10,}""", RegexOptions.None, MatchTimeoutMilliseconds)]
    private static partial Regex StripeKey();

    [GeneratedRegex("""(?<![A-Za-z0-9_-])AIza[0-9A-Za-z_-]{35}(?![0-9A-Za-z_-])""", RegexOptions.None, MatchTimeoutMilliseconds)]
    private static partial Regex GoogleApiKey();

    [GeneratedRegex("""(?<![A-Za-z0-9_-])ya29\.[0-9A-Za-z_-]{20,}""", RegexOptions.None, MatchTimeoutMilliseconds)]
    private static partial Regex GoogleOAuthToken();

    [GeneratedRegex("""(?<![A-Za-z0-9_-])xox[abposr]-[A-Za-z0-9-]{10,}""", RegexOptions.None, MatchTimeoutMilliseconds)]
    private static partial Regex SlackToken();

    [GeneratedRegex("""(?<![A-Za-z0-9_-])gh[pousr]_[A-Za-z0-9]{20,}""", RegexOptions.None, MatchTimeoutMilliseconds)]
    private static partial Regex GitHubToken();

    [GeneratedRegex("""(?<![A-Za-z0-9])(?:AKIA|ASIA)[A-Z0-9]{16}(?![A-Za-z0-9])""", RegexOptions.None, MatchTimeoutMilliseconds)]
    private static partial Regex AwsAccessKey();

    [GeneratedRegex("""((?<![A-Za-z0-9+.-])[A-Za-z][A-Za-z0-9+.-]*://[^ \t\r\n:/@]*:)[^ \t\r\n/@]+(?=@)""", RegexOptions.None, MatchTimeoutMilliseconds)]
    private static partial Regex UrlPassword();

    [GeneratedRegex("""((?<![A-Za-z0-9_-])(?:[Aa][Pp][Ii][_-]?[Kk][Ee][Yy]|[Aa][Cc][Cc][Ee][Ss][Ss][_-]?[Tt][Oo][Kk][Ee][Nn]|[Aa][Uu][Tt][Hh][_-]?[Tt][Oo][Kk][Ee][Nn]|[Cc][Ll][Ii][Ee][Nn][Tt][_-]?[Ss][Ee][Cc][Rr][Ee][Tt]|[Ss][Ee][Cc][Rr][Ee][Tt][_-]?[Kk][Ee][Yy]|[Tt][Oo][Kk][Ee][Nn]|[Pp][Aa][Ss][Ss][Ww][Oo][Rr][Dd]|[Pp][Aa][Ss][Ss][Ww][Dd]|[Pp][Ww][Dd])["']?[ \t]*[:=][ \t]*["']?)(?:[\uD800-\uDBFF][\uDC00-\uDFFF]|[\uD800-\uDBFF](?![\uDC00-\uDFFF])|(?<![\uD800-\uDBFF])[\uDC00-\uDFFF]|[^ \t\r\n"'&,;\uD800-\uDFFF]){4,}""", RegexOptions.None, MatchTimeoutMilliseconds)]
    private static partial Regex KeyValueSecret();

    // Letters a mail address may use beyond ASCII stop below the surrogates, so every SDK reads astral characters alike.
    [GeneratedRegex("""(?<![A-Za-z0-9._%+\u00C0-\uD7FF-])[A-Za-z0-9._%+\u00C0-\uD7FF-]+@[A-Za-z0-9\u00C0-\uD7FF-]+(?:\.[A-Za-z0-9\u00C0-\uD7FF-]+)*\.[A-Za-z\u00C0-\uD7FF]{2,}""", RegexOptions.None, MatchTimeoutMilliseconds)]
    private static partial Regex Email();

    [GeneratedRegex("""(?<![A-Za-z0-9.])(?:(?:25[0-5]|2[0-4][0-9]|1[0-9]{2}|[1-9]?[0-9])\.){3}(?:25[0-5]|2[0-4][0-9]|1[0-9]{2}|[1-9]?[0-9])(?![0-9]|\.[0-9])""", RegexOptions.None, MatchTimeoutMilliseconds)]
    private static partial Regex IPv4();

    [GeneratedRegex("""(?<![A-Za-z0-9:.])(?:[0-9A-Fa-f]{0,4}:){2,7}[0-9A-Fa-f]{0,4}(?![A-Za-z0-9:])""", RegexOptions.None, MatchTimeoutMilliseconds)]
    private static partial Regex IPv6();

    [GeneratedRegex("""(?<![A-Za-z0-9])[A-Z]{2}[0-9]{2}(?: ?[A-Z0-9]{4}){2,7}(?: ?[A-Z0-9]{1,4})?(?![A-Za-z0-9])""", RegexOptions.None, MatchTimeoutMilliseconds)]
    private static partial Regex Iban();

    [GeneratedRegex("""(?<![0-9-])[0-9]{3}-[0-9]{2}-[0-9]{4}(?![0-9-])""", RegexOptions.None, MatchTimeoutMilliseconds)]
    private static partial Regex UsSsn();

    [GeneratedRegex("""(?<![0-9])[0-9](?:[ -]?[0-9]){12,18}(?![0-9])""", RegexOptions.None, MatchTimeoutMilliseconds)]
    private static partial Regex Card();

    [GeneratedRegex("""(?<![A-Za-z0-9+])(?<![0-9][ .-])(?:\+[0-9]{1,3}(?:[ .-]?(?:\([0-9]{1,4}\)|[0-9]{1,4})){2,6}|(?:\([0-9]{2,4}\)[ .-]?|[0-9]{2,4}[ .-])[0-9]{3,4}[ .-][0-9]{3,4}|[0-9]{4,5}[ .-][0-9]{5,6})(?![0-9A-Za-z]|[ .-][0-9])""", RegexOptions.None, MatchTimeoutMilliseconds)]
    private static partial Regex Phone();

    [GeneratedRegex("""(?<![0-9-])[0-9]{3}-[0-9]{2}-[0-9]{4}(?=-(?![0-9]))""", RegexOptions.None, MatchTimeoutMilliseconds)]
    private static partial Regex UsSsnTrailingHyphen();

    [GeneratedRegex("""(?<![A-Za-z0-9_-])gsk_[A-Za-z0-9]{52,}""", RegexOptions.None, MatchTimeoutMilliseconds)]
    private static partial Regex GroqApiKey();

    [GeneratedRegex("""(?<![A-Za-z0-9_-])xai-[A-Za-z0-9_]{80,}""", RegexOptions.None, MatchTimeoutMilliseconds)]
    private static partial Regex XaiApiKey();

    [GeneratedRegex("""(?<![A-Za-z0-9_-])hf_[A-Za-z0-9]{34,}""", RegexOptions.None, MatchTimeoutMilliseconds)]
    private static partial Regex HuggingFaceToken();

    [GeneratedRegex("""(?<=_)(?<![A-Za-z0-9_-]_)(?:[Bb]earer[ \t]+[A-Za-z0-9._~+/-]{16,}=*|eyJ[A-Za-z0-9_-]+\.eyJ[A-Za-z0-9_-]+\.[A-Za-z0-9_-]+|sk-[A-Za-z0-9_-]{16,}|(?:sk|rk)_(?:live|test)_[A-Za-z0-9]{10,}|AIza[0-9A-Za-z_-]{35}(?![0-9A-Za-z-]|_[0-9A-Za-z_-])|ya29\.[0-9A-Za-z_-]{20,}|xox[abposr]-[A-Za-z0-9-]{10,}|gh[pousr]_[A-Za-z0-9]{20,}|gsk_[A-Za-z0-9]{52,}|xai-[A-Za-z0-9_]{80,}|hf_[A-Za-z0-9]{34,})""", RegexOptions.None, MatchTimeoutMilliseconds)]
    private static partial Regex KeyAfterUnderscore();

    /// <summary>The validation the fixture names <paramref name="check"/>; <see langword="null"/> for none.</summary>
    internal static MatchCheck? CheckNamed(string? check) => check switch
    {
        null => null,
        "luhn" => Luhn,
        "card_trailing_group" => CardTrailingGroup,
        "ipv6" => IPv6Groups,
        "phone" => PhoneDigits,
        "ssn" => Ssn,
        "iban" => IbanChecksum,
        _ => throw new ArgumentOutOfRangeException(nameof(check), check, "unknown redaction check"),
    };

    private static bool IsDigit(char c) => c is >= '0' and <= '9';

    private static int DigitCount(ReadOnlySpan<char> s)
    {
        var n = 0;
        foreach (var c in s)
        {
            if (IsDigit(c)) n++;
        }
        return n;
    }

    private static bool Luhn(ReadOnlySpan<char> match)
    {
        var sum = 0;
        var i = 0;
        for (var k = match.Length - 1; k >= 0; k--)
        {
            if (!IsDigit(match[k])) continue;
            var d = match[k] - '0';
            if (i++ % 2 == 1)
            {
                d *= 2;
                if (d > 9) d -= 9;
            }
            sum += d;
        }
        return sum % 10 == 0;
    }

    // The match ends in a space or hyphen and one or two digits, and what precedes them is a card number.
    private static bool CardTrailingGroup(ReadOnlySpan<char> match)
    {
        var n = match.Length;
        // The leftmost separator wins, as /[ -][0-9]{1,2}$/ finds it.
        for (var k = 3; k >= 2; k--)
        {
            if (n < k || match[n - k] is not (' ' or '-') || DigitCount(match[(n - k + 1)..]) != k - 1) continue;
            var head = match[..(n - k)];
            return DigitCount(head) >= 13 && Luhn(head);
        }
        return false;
    }

    private static readonly SearchValues<char> HexDigits = SearchValues.Create("0123456789ABCDEFabcdef");

    // Exactly 8 groups, or fewer with a single "::".
    private static bool IPv6Groups(ReadOnlySpan<char> match)
    {
        if (!match.ContainsAny(HexDigits)) return false;
        var halves = match.ToString().Split("::");
        if (halves.Length > 2) return false;
        var parts = halves.Where(h => h.Length > 0).SelectMany(h => h.Split(':')).ToList();
        if (parts.Exists(p => p.Length == 0)) return false;
        return halves.Length == 2 ? parts.Count <= 7 : parts.Count == 8;
    }

    private static bool PhoneDigits(ReadOnlySpan<char> match)
    {
        var n = DigitCount(match);
        return match.StartsWith("+") ? n is >= 9 and <= 15 : n is >= 10 and <= 12;
    }

    // Area 000, 666 and 900-999, group 00 and serial 0000 are never issued.
    private static bool Ssn(ReadOnlySpan<char> match) =>
        match.Length == 11
        && match[3] == '-'
        && match[6] == '-'
        && match[..3] is not ("000" or "666")
        && match[0] != '9'
        && match[4..6] is not "00"
        && match[7..] is not "0000";

    // ISO 13616: country and check digits moved to the end, letters as 10..35, mod 97 is 1.
    private static bool IbanChecksum(ReadOnlySpan<char> match)
    {
        var compact = match.ToString().Replace(" ", "", StringComparison.Ordinal);
        if (compact.Length is < 15 or > 34) return false;
        var rest = 0;
        foreach (var c in compact[4..] + compact[..4])
        {
            rest = c is >= 'A' and <= 'Z' ? ((rest * 100) + c - 55) % 97 : ((rest * 10) + c - '0') % 97;
        }
        return rest == 1;
    }
}
