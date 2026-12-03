using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Xunit;

namespace RudderStack.AI.Tests;

public sealed class ContextTests : IDisposable
{
    private const string SessionCookie = "rl_session=RS_ENC_v3_eyJpZCI6MTc2MDM0MjQ5OTk5OSwibWFudWFsVHJhY2siOnRydWV9";
    private const long CookieSession = 1760342499999;

    private readonly List<string> warnings = [];

    public ContextTests()
    {
        RudderStackAI.ResetForTests();
        Warnings.Sink = warnings.Add;
    }

    public void Dispose() => RudderStackAI.ResetForTests();

    // --- UseContext

    [Fact]
    public async Task UseContext_FlowsIntoAwaitedAndChildTasks()
    {
        Assert.Null(RudderStackAI.CurrentContext);

        using (RudderStackAI.UseContext(new AIContextValues { UserId = "u1", Feature = "chat" }))
        {
            await Task.Yield();
            Assert.Equal("u1", RudderStackAI.CurrentContext?.UserId);

            var inChild = await Task.Run(async () =>
            {
                await Task.Delay(1);
                return RudderStackAI.CurrentContext?.UserId;
            });
            Assert.Equal("u1", inChild);
            Assert.Equal("chat", RudderStackAI.CurrentContext?.Feature);
        }

        Assert.Null(RudderStackAI.CurrentContext);
    }

    [Fact]
    public async Task UseContext_DoesNotLeakAcrossParallelFlows()
    {
        using var bothSet = new Barrier(2);

        async Task<string?> Flow(string user)
        {
            using (RudderStackAI.UseContext(new AIContextValues { UserId = user }))
            {
                bothSet.SignalAndWait(TimeSpan.FromSeconds(10));
                await Task.Yield();
                return RudderStackAI.CurrentContext?.UserId;
            }
        }

        var results = await Task.WhenAll(Task.Run(() => Flow("alice")), Task.Run(() => Flow("bob")));

        Assert.Equal(["alice", "bob"], results);
        Assert.Null(RudderStackAI.CurrentContext);
    }

    [Fact]
    public async Task UseContext_InsideReturnedAsyncMethod_DoesNotLeakToCaller()
    {
        static async Task OpenInsideAsyncHelper()
        {
            RudderStackAI.UseContext(new AIContextValues { UserId = "lost" });
            await Task.Yield();
        }

        await OpenInsideAsyncHelper();
        Assert.Null(RudderStackAI.CurrentContext);

        // A synchronous helper shares the caller's flow, so the scope it returns is the caller's to dispose.
        static IDisposable OpenInsideSyncHelper() => RudderStackAI.UseContext(new AIContextValues { UserId = "kept" });
        using (OpenInsideSyncHelper())
        {
            await Task.Yield();
            Assert.Equal("kept", RudderStackAI.CurrentContext?.UserId);
        }
        Assert.Null(RudderStackAI.CurrentContext);
    }

    [Fact]
    public void UseContext_NestedScopes_MergeOverOuterAndRestore()
    {
        var outerApp = new Dictionary<string, object?> { ["page"] = "outer" };
        var innerApp = new Dictionary<string, object?> { ["page"] = "inner" };
        Func<bool> gone = () => false;

        var outerScope = RudderStackAI.UseContext(new AIContextValues
        {
            UserId = "u1",
            Feature = "chat",
            AccountId = "acct",
            Surface = "web",
            Context = outerApp,
            Disconnected = gone,
            CookieHeader = SessionCookie,
        });
        var outer = RudderStackAI.CurrentContext;

        using (RudderStackAI.UseContext(new AIContextValues { UserId = "", ConversationId = "c1", Variant = "control", Context = innerApp }))
        {
            var merged = RudderStackAI.CurrentContext!;
            Assert.Equal("u1", merged.UserId);
            Assert.Equal("chat", merged.Feature);
            Assert.Equal("acct", merged.AccountId);
            Assert.Equal("web", merged.Surface);
            Assert.Equal("c1", merged.ConversationId);
            Assert.Equal("control", merged.Variant);
            Assert.Same(innerApp, merged.Context); // a set Context replaces the enclosing one
            Assert.Same(gone, merged.Disconnected);
            Assert.Same(outer!.Cookies, merged.Cookies);
        }

        Assert.Same(outer, RudderStackAI.CurrentContext);
        outerScope.Dispose();
        Assert.Null(RudderStackAI.CurrentContext);
        outerScope.Dispose();
        Assert.Null(RudderStackAI.CurrentContext);
    }

    [Fact]
    public void UseContext_KeepsOnlyRudderStackCookies()
    {
        using (RudderStackAI.UseContext(new AIContextValues
        {
            CookieHeader = "_ga=GA1.1.1; rl_anonymous_id=abc; theme=dark",
            Cookies = new Dictionary<string, string> { ["rl_session"] = "def", ["auth"] = "secret" },
        }))
        {
            var current = RudderStackAI.CurrentContext!;
            Assert.Null(current.CookieHeader);
            Assert.Equal(
                [new KeyValuePair<string, string>("rl_anonymous_id", "abc"), new KeyValuePair<string, string>("rl_session", "def")],
                current.Cookies!.OrderBy(p => p.Key, StringComparer.Ordinal));

            // Only unrelated cookies: the enclosing RudderStack cookies stay in force.
            using (RudderStackAI.UseContext(new AIContextValues { CookieHeader = "theme=light" }))
            {
                Assert.Same(current.Cookies, RudderStackAI.CurrentContext!.Cookies);
            }
        }
    }

    [Fact]
    public void UseContext_UnreadableCookies_KeepsOuterAndNeverThrows()
    {
        using (RudderStackAI.UseContext(new AIContextValues { UserId = "u1" }))
        {
            var outer = RudderStackAI.CurrentContext;
            using (RudderStackAI.UseContext(new AIContextValues { UserId = "u2", Cookies = new ThrowingMap<string>() }))
            {
                Assert.Same(outer, RudderStackAI.CurrentContext);
            }
            Assert.Same(outer, RudderStackAI.CurrentContext);
        }
        Assert.Single(warnings);
    }

    // --- Identity

    [Fact]
    public void Identity_NoneGivesSystemAnonymousId()
    {
        var none = IdentityResolver.Resolve(default, RudderStackAI.CurrentContext);
        Assert.Null(none.UserId);
        Assert.Null(none.AnonymousId); // kept unset, as interactions and snapshots store it
        Assert.Equal("ai_system", none.EventAnonymousId);

        Assert.Null(IdentityResolver.Resolve(new IdentityInputs { UserId = "u1" }, null).EventAnonymousId);
        Assert.Equal("a1", IdentityResolver.Resolve(new IdentityInputs { AnonymousId = "a1" }, null).EventAnonymousId);
        using (RudderStackAI.UseContext(new AIContextValues { UserId = "ctx_user" }))
        {
            Assert.Null(IdentityResolver.Resolve(default, RudderStackAI.CurrentContext).EventAnonymousId);
        }
    }

    [Fact]
    public void Identity_ReadsTheScopesCookies()
    {
        using (RudderStackAI.UseContext(new AIContextValues { CookieHeader = SessionCookie }))
        {
            Assert.Equal(CookieSession, IdentityResolver.Resolve(default, RudderStackAI.CurrentContext).SessionId);
        }
    }

    // --- App context (message context)

    public static TheoryData<string, bool, string> CutKinds() => new()
    {
        { "cycle", false, """{"keep":"x"}""" },
        { "cycle", true, "{}" },
        { "throwing_getter", false, """{"keep":"x","sessionId":{"Secret":null}}""" },
        { "throwing_getter", true, """{"sessionId":{"Secret":null}}""" },
        { "throwing_converter", false, """{"keep":"x","sessionId":null}""" },
        { "throwing_converter", true, """{"sessionId":null}""" },
    };

    [Theory]
    [MemberData(nameof(CutKinds))]
    public void AppContext_CutSessionIdKey_StillHidesCookieSession(string kind, bool onlySession, string expected)
    {
        var app = new Dictionary<string, object?>();
        if (!onlySession) app["keep"] = "x";
        app["sessionId"] = kind switch
        {
            "cycle" => app,
            "throwing_getter" => new ThrowingGetter(),
            _ => new ThrowingConverterValue(),
        };

        using (RudderStackAI.UseContext(new AIContextValues { CookieHeader = SessionCookie, Context = app }))
        {
            var context = RudderStackAI.CurrentContext!;
            var identity = IdentityResolver.Resolve(default, context);
            Assert.Equal(CookieSession, identity.SessionId);

            var sent = MessageContext.Build(context.Context, identity.SessionId);

            // The app's key hides the cookie session even when its value was cut (a cycle) or partly unreadable (a throw).
            Assert.Equal(expected, sent?.ToJsonString());
        }
    }

    [Fact]
    public void AppContext_CookieSessionAddedUnlessTheAppSetsOne()
    {
        var plain = new Dictionary<string, object?> { ["page"] = "/x" };
        var added = MessageContext.Build(plain, CookieSession)!;
        Assert.Equal(["page", "sessionId"], added.Select(p => p.Key));
        Assert.Equal(CookieSession, added["sessionId"]!.GetValue<long>());
        Assert.Equal(CookieSession, MessageContext.Build(null, CookieSession)!["sessionId"]!.GetValue<long>());
        Assert.Null(MessageContext.Build(null, null));

        var own = new Dictionary<string, object?> { ["sessionId"] = 42 };
        Assert.Equal("""{"sessionId":42}""", MessageContext.Build(own, CookieSession)!.ToJsonString());
    }

    [Fact]
    public void AppContext_ThrowingMember_NullForThatValueKeepsRest()
    {
        var nested = new Dictionary<string, object?> { ["ok"] = 1, ["bad"] = new ThrowingGetter() };
        var app = new Dictionary<string, object?>
        {
            ["keep"] = "x",
            ["getter"] = new ThrowingGetter(),
            ["converter"] = new ThrowingConverterValue(),
            ["poco"] = new Poco { Name = "n" },
            ["nested"] = nested,
            ["list"] = new List<object?> { 1, new ThrowingGetter(), "two" },
        };

        var sent = MessageContext.Build(app, null);

        Assert.Equal(
            """{"keep":"x","getter":{"Secret":null},"converter":null,"poco":{"Name":"n"},"nested":{"ok":1,"bad":{"Secret":null}},"list":[1,{"Secret":null},"two"]}""",
            sent!.ToJsonString());
        Assert.Equal(2, nested.Count); // the app's own maps are never changed
        Assert.Equal(6, app.Count);
    }

    [Fact]
    public void AppContext_SharedValueAndCycle_SharedCopiedCycleCut()
    {
        var shared = new Dictionary<string, object?> { ["v"] = 1 };
        var app = new Dictionary<string, object?> { ["a"] = shared, ["b"] = shared, ["list"] = new object?[] { 1, "two", shared }, ["n"] = 2.5 };
        app["self"] = app;

        var sent = MessageContext.Build(app, null)!;

        Assert.Equal("""{"a":{"v":1},"b":{"v":1},"list":[1,"two",{"v":1}],"n":2.5}""", sent.ToJsonString());
    }

    [Fact]
    public void AppContext_DeeperThan64Levels_CutAtThatDepth()
    {
        var root = new Dictionary<string, object?> { ["keep"] = "x" };
        var level = root;
        for (var depth = 2; depth <= 70; depth++)
        {
            var next = new Dictionary<string, object?> { ["d"] = depth };
            level["child"] = next;
            level = next;
        }

        var sent = MessageContext.Build(root, null)!;

        var levels = 1;
        for (var node = sent; node["child"] is JsonObject child; node = child) levels++;
        Assert.Equal(64, levels);
    }

    private sealed class Poco
    {
        public string? Name { get; init; }
    }

    private sealed class ThrowingGetter
    {
        public string Secret { get => throw new InvalidOperationException(field); } = "getter failed";
    }

    [JsonConverter(typeof(ThrowingConverter))]
    private sealed class ThrowingConverterValue;

    private sealed class ThrowingConverter : JsonConverter<ThrowingConverterValue>
    {
        public override ThrowingConverterValue Read(ref System.Text.Json.Utf8JsonReader reader, Type typeToConvert, System.Text.Json.JsonSerializerOptions options) =>
            throw new NotSupportedException();

        public override void Write(System.Text.Json.Utf8JsonWriter writer, ThrowingConverterValue value, System.Text.Json.JsonSerializerOptions options) =>
            throw new InvalidOperationException("converter failed");
    }

    private sealed class ThrowingMap<T> : IReadOnlyDictionary<string, T>
    {
        public T this[string key] => throw new InvalidOperationException();
        public IEnumerable<string> Keys => throw new InvalidOperationException();
        public IEnumerable<T> Values => throw new InvalidOperationException();
        public int Count => throw new InvalidOperationException();
        public bool ContainsKey(string key) => throw new InvalidOperationException();
        public bool TryGetValue(string key, out T value) => throw new InvalidOperationException();
        public IEnumerator<KeyValuePair<string, T>> GetEnumerator() => throw new InvalidOperationException();
        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
    }
}
