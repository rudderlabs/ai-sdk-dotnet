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

    public static TheoryData<string, bool> CutKinds() => new()
    {
        { "cycle", false },
        { "cycle", true },
        { "throwing_getter", false },
        { "throwing_getter", true },
        { "throwing_converter", false },
        { "throwing_converter", true },
    };

    [Theory]
    [MemberData(nameof(CutKinds))]
    public void AppContext_CutSessionIdKey_StillHidesCookieSession(string kind, bool onlySession)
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

            Assert.NotNull(sent);
            Assert.False(sent.ContainsKey("sessionId"));
            Assert.Equal(onlySession ? Array.Empty<string>() : ["keep"], sent.Keys);
        }
    }

    [Fact]
    public void AppContext_CookieSessionAddedUnlessTheAppSetsOne()
    {
        var plain = new Dictionary<string, object?> { ["page"] = "/x" };
        var added = MessageContext.Build(plain, CookieSession);
        Assert.Equal(["page", "sessionId"], added!.Keys);
        Assert.Equal(CookieSession, added["sessionId"]);
        Assert.Equal(CookieSession, MessageContext.Build(null, CookieSession)!["sessionId"]);
        Assert.Null(MessageContext.Build(null, null));

        var own = new Dictionary<string, object?> { ["sessionId"] = 42 };
        Assert.Same(own, MessageContext.Build(own, CookieSession));
    }

    [Fact]
    public void AppContext_ThrowingMember_DropsKeyKeepsRest()
    {
        var errors = new List<(Exception Error, ErrorInfo Info)>();
        RudderStackAI.Configure(o => o.OnError = (e, i) => errors.Add((e, i)));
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

        Assert.NotNull(sent);
        Assert.Equal(["keep", "poco", "nested", "list"], sent.Keys);
        Assert.Equal("x", sent["keep"]);
        Assert.Equal("""{"Name":"n"}""", Json(sent["poco"]));
        Assert.Equal("""{"ok":1}""", Json(sent["nested"]));
        Assert.Equal("""[1,"two"]""", Json(sent["list"]));
        Assert.Equal(2, nested.Count); // the app's own maps are never changed
        Assert.Equal(6, app.Count);
        var report = Assert.Single(errors);
        Assert.Equal(ErrorKind.Internal, report.Info.Kind);
    }

    [Fact]
    public void AppContext_UnchangedContainers_PassAsTheOriginalObject()
    {
        var shared = new Dictionary<string, object?> { ["v"] = 1 };
        var list = new object?[] { 1, "two", shared };
        var app = new Dictionary<string, object?> { ["a"] = shared, ["b"] = shared, ["list"] = list, ["n"] = 2.5 };

        Assert.Same(app, MessageContext.Build(app, null));

        app["self"] = app;
        var cut = MessageContext.Build(app, null)!;
        Assert.NotSame(app, cut);
        Assert.Equal(["a", "b", "list", "n"], cut.Keys);
        Assert.Same(shared, cut["a"]);
        Assert.Same(shared, cut["b"]);
        Assert.Same(list, cut["list"]);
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
        for (var node = sent; node.TryGetValue("child", out var child); node = (IReadOnlyDictionary<string, object?>)child!) levels++;
        Assert.Equal(64, levels);
    }

    private static string Json(object? value) => System.Text.Json.JsonSerializer.Serialize(value);

    private sealed class Poco
    {
        public string? Name { get; init; }
    }

    private sealed class ThrowingGetter
    {
        private readonly string message = "getter failed";

        public string Secret => throw new InvalidOperationException(message);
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
