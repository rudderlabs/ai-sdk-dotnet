using System.Text.Json;
using System.Text.Json.Nodes;
using RudderStack.AI.TestKit;
using Xunit;

namespace RudderStack.AI.Tests;

public sealed class CookiesTests : IDisposable
{
    private const string Fixture = "cookies-v3.json";
    private const string AnonymousCookie = "RS_ENC_v3_IjlmN2UxYzJhLTRiM2QtNGU1Zi04YTZiLTdjOGQ5ZTBmMWEyYiI%3D";
    private const string AnonymousId = "9f7e1c2a-4b3d-4e5f-8a6b-7c8d9e0f1a2b";
    private const string UserCookie = "RS_ENC_v3_InVzw6lyXzQyIOKckyI%3D";
    private const string CookieUserId = "usér_42 ✓";
    private const string SessionCookie = "RS_ENC_v3_eyJpZCI6MTc2MDM0MjQ5OTk5OSwibWFudWFsVHJhY2siOnRydWV9";
    private const long SessionId = 1760342499999;
    private const string AllThree = $"rl_anonymous_id={AnonymousCookie}; rl_user_id={UserCookie}; rl_session={SessionCookie}";

    private readonly List<string> warnings = [];

    public CookiesTests()
    {
        RudderStackAI.ResetForTests();
        Warnings.Sink = warnings.Add;
    }

    public void Dispose() => RudderStackAI.ResetForTests();

    public static TheoryData<string, string> FixtureCases()
    {
        var data = new TheoryData<string, string>();
        var root = FixtureLoader.Load(Fixture).Document.RootElement;
        foreach (var section in new[] { "values", "identities" })
        {
            foreach (var c in root.GetProperty(section).EnumerateArray()) data.Add(section, c.GetProperty("name").GetString()!);
        }
        return data;
    }

    [Fact]
    public void Cookies_Fixture_HasBothSections()
    {
        var root = FixtureLoader.Load(Fixture).Document.RootElement;
        Assert.True(root.GetProperty("values").GetArrayLength() > 0);
        Assert.True(root.GetProperty("identities").GetArrayLength() > 0);
    }

    [Theory]
    [MemberData(nameof(FixtureCases))]
    public void Cookies_Fixture(string section, string name)
    {
        var c = FixtureLoader.Load(Fixture).Document.RootElement.GetProperty(section).EnumerateArray()
            .Single(e => e.GetProperty("name").GetString() == name);
        if (section == "values")
        {
            var decoded = Cookies.Decode(c.GetProperty("raw").GetString()!);
            var expected = c.GetProperty("decoded");
            if (expected.ValueKind == JsonValueKind.Null)
            {
                Assert.Null(decoded);
            }
            else
            {
                Assert.NotNull(decoded);
                Assert.True(
                    JsonNode.DeepEquals(JsonNode.Parse(expected.GetRawText()), JsonNode.Parse(decoded.Value.GetRawText())),
                    $"expected {expected.GetRawText()}, got {decoded.Value.GetRawText()}");
            }
            return;
        }

        var input = c.GetProperty("cookies");
        var identity = input.ValueKind == JsonValueKind.String
            ? Cookies.Parse(input.GetString())
            : Cookies.Parse(null, input.EnumerateObject().ToDictionary(p => p.Name, p => p.Value.GetString()!));
        var want = c.GetProperty("expected");
        Assert.Equal(StringOf(want, "anonymous_id"), identity.AnonymousId);
        Assert.Equal(StringOf(want, "user_id"), identity.UserId);
        Assert.Equal(want.TryGetProperty("session_id", out var s) ? (long?)s.GetInt64() : null, identity.SessionId);
    }

    [Fact]
    public void Cookies_HeaderAndMap_MapWinsPerName()
    {
        var identity = Cookies.Parse(
            $"rl_anonymous_id=RS_ENC_v3_ImZpcnN0LWFub255bW91cy1pZCI%3D; rl_session={SessionCookie}",
            new Dictionary<string, string> { ["rl_anonymous_id"] = AnonymousCookie });

        Assert.Equal(AnonymousId, identity.AnonymousId);
        Assert.Equal(SessionId, identity.SessionId);
    }

    [Fact]
    public void Cookies_SessionEnded_ReadsTheInjectedClock()
    {
        // expiresAt 4102444800000 is 2100-01-01T00:00:00Z.
        const string session = "RS_ENC_v3_eyJpZCI6MTc2MDM0MjQwMDEyMywiZXhwaXJlc0F0Ijo0MTAyNDQ0ODAwMDAwLCJ0aW1lb3V0IjoxODAwMDAwLCJhdXRvVHJhY2siOnRydWUsInNlc3Npb25TdGFydCI6dHJ1ZX0%3D";
        var clock = new Microsoft.Extensions.Time.Testing.FakeTimeProvider(DateTimeOffset.FromUnixTimeMilliseconds(4102444799999));
        RudderStackAI.Clock = clock;
        Assert.Equal(1760342400123, Cookies.Parse("rl_session=" + session).SessionId);

        clock.Advance(TimeSpan.FromMilliseconds(2));
        Assert.Null(Cookies.Parse("rl_session=" + session).SessionId);
    }

    [Fact]
    public void Cookies_LoneSurrogateJson_SkipsOnlyThatCookie()
    {
        var errors = new List<ErrorInfo>();
        RudderStackAI.Configure(o => o.OnError = (_, i) => errors.Add(i));
        const string loneSurrogateString = "%22%5CuD800%22"; // "\uD800"
        const string sessionWithLoneSurrogateKey = "%7B%22%5CuD800%22%3A1%2C%22id%22%3A1760342499999%7D"; // {"\uD800":1,"id":1760342499999}

        var userUnreadable = IdentityResolver.Resolve(
            new IdentityInputs { CookieHeader = $"rl_anonymous_id={AnonymousCookie}; rl_user_id={loneSurrogateString}; rl_session={sessionWithLoneSurrogateKey}" },
            null);
        Assert.Equal(AnonymousId, userUnreadable.AnonymousId);
        Assert.Null(userUnreadable.UserId);
        Assert.Equal(SessionId, userUnreadable.SessionId);

        var anonymousUnreadable = IdentityResolver.Resolve(
            new IdentityInputs { CookieHeader = $"rl_anonymous_id={loneSurrogateString}; rl_user_id={UserCookie}" }, null);
        Assert.Null(anonymousUnreadable.AnonymousId);
        Assert.Equal(CookieUserId, anonymousUnreadable.UserId);

        Assert.Empty(errors);
        Assert.Empty(warnings);
    }

    [Fact]
    public void Cookies_RudderStackOnly_DropsTheAppsOwnCookies()
    {
        var kept = Cookies.RudderStackOnly(
            $"_ga=GA1.1.1; rl_anonymous_id={AnonymousCookie}; theme=dark",
            new Dictionary<string, string> { ["rl_session"] = SessionCookie, ["auth"] = "secret" });

        Assert.NotNull(kept);
        Assert.Equal(["rl_anonymous_id", "rl_session"], kept.Keys.Order(StringComparer.Ordinal));
        Assert.Equal(AnonymousCookie, kept["rl_anonymous_id"]);
        Assert.Null(Cookies.RudderStackOnly("_ga=GA1.1.1; theme=dark", null));
        Assert.Null(Cookies.RudderStackOnly(null, null));
    }

    // --- IdentityResolver

    [Fact]
    public void Identity_FromCookies_WhenNothingExplicit()
    {
        var identity = IdentityResolver.Resolve(new IdentityInputs { CookieHeader = AllThree }, null);

        Assert.Equal(CookieUserId, identity.UserId);
        Assert.Equal(AnonymousId, identity.AnonymousId);
        Assert.Equal(SessionId, identity.SessionId);
    }

    [Fact]
    public void Identity_OptionsThenContextThenCookies()
    {
        var context = new AIContextValues { UserId = "ctx_user", AnonymousId = "ctx_anon" };

        var fromOptions = IdentityResolver.Resolve(
            new IdentityInputs { UserId = "opt_user", AnonymousId = "opt_anon", CookieHeader = AllThree }, context);
        Assert.Equal("opt_user", fromOptions.UserId);
        Assert.Equal("opt_anon", fromOptions.AnonymousId);
        Assert.Equal(SessionId, fromOptions.SessionId);

        var fromContext = IdentityResolver.Resolve(new IdentityInputs { UserId = "", CookieHeader = AllThree }, context);
        Assert.Equal("ctx_user", fromContext.UserId);
        Assert.Equal("ctx_anon", fromContext.AnonymousId);
    }

    [Fact]
    public void Identity_ExplicitAnonymousVisitor_NeverTakesCookieUserId()
    {
        var identity = IdentityResolver.Resolve(new IdentityInputs { AnonymousId = "visitor", CookieHeader = AllThree }, null);

        Assert.Null(identity.UserId);
        Assert.Equal("visitor", identity.AnonymousId);
        Assert.Equal(SessionId, identity.SessionId);
    }

    [Fact]
    public void Identity_OwnCookiesWinOverTheContexts()
    {
        var context = new AIContextValues
        {
            Cookies = new Dictionary<string, string> { ["rl_anonymous_id"] = "RS_ENC_v3_ImZpcnN0LWFub255bW91cy1pZCI%3D" },
        };

        Assert.Equal(AnonymousId, IdentityResolver.Resolve(new IdentityInputs { CookieHeader = AllThree }, context).AnonymousId);
        Assert.Equal("first-anonymous-id", IdentityResolver.Resolve(default, context).AnonymousId);
    }

    [Fact]
    public void Identity_CookiesOff_IgnoresCookies()
    {
        var context = new AIContextValues { CookieHeader = AllThree };
        RudderStackAI.Configure(o => o.IdentityFromCookies = false);

        Assert.Equal(default, IdentityResolver.Resolve(new IdentityInputs { CookieHeader = AllThree }, null));
        Assert.Equal(
            AnonymousId,
            IdentityResolver.Resolve(new IdentityInputs { CookieHeader = AllThree, IdentityFromCookies = true }, context).AnonymousId);

        RudderStackAI.Configure(o => o.IdentityFromCookies = true);
        Assert.Null(IdentityResolver.Resolve(new IdentityInputs { CookieHeader = AllThree, IdentityFromCookies = false }, null).AnonymousId);
    }

    [Fact]
    public void Identity_UnreadableCookies_NeverThrow()
    {
        var hostile = new ThrowingCookies();

        var identity = IdentityResolver.Resolve(new IdentityInputs { UserId = "u", Cookies = hostile }, null);

        Assert.Equal("u", identity.UserId);
        Assert.Null(identity.SessionId);
        var warning = Assert.Single(warnings);
        Assert.DoesNotContain("cookie jar", warning, StringComparison.Ordinal);
    }

    private static string? StringOf(JsonElement e, string key) => e.TryGetProperty(key, out var v) ? v.GetString() : null;

    private sealed class ThrowingCookies : IReadOnlyDictionary<string, string>
    {
        public string this[string key] => throw new InvalidOperationException("cookie jar");
        public IEnumerable<string> Keys => throw new InvalidOperationException("cookie jar");
        public IEnumerable<string> Values => throw new InvalidOperationException("cookie jar");
        public int Count => throw new InvalidOperationException("cookie jar");
        public bool ContainsKey(string key) => throw new InvalidOperationException("cookie jar");
        public bool TryGetValue(string key, out string value) => throw new InvalidOperationException("cookie jar");
        public IEnumerator<KeyValuePair<string, string>> GetEnumerator() => throw new InvalidOperationException("cookie jar");
        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
    }
}
