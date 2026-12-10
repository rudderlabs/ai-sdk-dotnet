using System.Collections;
using System.Text.Json.Nodes;
using Xunit;

namespace RudderStack.AI.Tests;

public sealed class SessionLookupTests : IDisposable
{
    private static readonly Dictionary<string, string> Cookies = new() { ["rl_session"] = "{\"id\":1700000000000}" };
    public SessionLookupTests() => RudderStackAI.ResetForTests();
    public void Dispose() => RudderStackAI.ResetForTests();

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void LookupFailure_NeverRevealsCookieSession(bool storedOverride)
    {
        var recorder = Captured.Configure(o => o.EmitSpans = true);
        Interaction run;
        if (storedOverride)
        {
            var paused = RudderStackAI.StartInteraction(new() { UserId = "u", Cookies = Cookies, Context = new Dictionary<string, object?> { ["sessionId"] = "app-hidden" } }).Pause()!;
            run = RudderStackAI.StartInteraction(new() { Resume = paused, Context = new ThrowingLookup(new Dictionary<string, object?> { ["live"] = 1 }) });
        }
        else
        {
            run = RudderStackAI.StartInteraction(new() { UserId = "u", Cookies = Cookies, Context = new ThrowingLookup(new Dictionary<string, object?> { ["sessionId"] = "app-hidden" }) });
        }
        using (run.Activate())
        {
            RudderStackAI.TrackAction(new() { InteractionId = run.Id, ConversationId = "c", ActionType = ActionTypes.Shared });
            RudderStackAI.StartSpan(new() { Name = "agent", Operation = SpanOperation.InvokeAgent }).End();
        }
        run.End();
        Assert.Single(recorder.Named("ai_user_action"));
        Assert.Single(recorder.Named("ai_otel_span"));
        Assert.All(recorder.Tracks, track =>
            Assert.DoesNotContain("1700000000000", track["context"]!.ToJsonString(), StringComparison.Ordinal));
        // The readable entries still go: the failed lookup only keeps the cookie session out.
        var end = (JsonObject)recorder.Tracks.Last(t => (string?)t["event"] == "ai_response_received")["context"]!;
        if (storedOverride) Assert.Equal(1, (long)end["live"]!);
        else Assert.Equal("app-hidden", (string?)end["sessionId"]);
    }

    [Fact]
    public void Helper_LookupFailure_NeverRevealsCookieSession()
    {
        var recorder = Captured.Configure();
        using (RudderStackAI.UseContext(new() { UserId = "u", Cookies = Cookies, Context = new ThrowingLookup(new Dictionary<string, object?> { ["sessionId"] = "app-hidden" }) }))
            RudderStackAI.TrackAction(new() { InteractionId = "i", ConversationId = "c", ActionType = ActionTypes.Shared });
        var action = Assert.Single(recorder.Tracks);
        Assert.Equal("app-hidden", (string?)action["context"]!["sessionId"]);
    }

    [Fact]
    public void Helper_NoCookieSession_KeepsAMapWhoseLookupFails()
    {
        var recorder = Captured.Configure();
        using (RudderStackAI.UseContext(new() { UserId = "u", Context = new ThrowingLookup(new Dictionary<string, object?> { ["a"] = 1 }) }))
            RudderStackAI.TrackAction(new() { InteractionId = "i", ConversationId = "c", ActionType = ActionTypes.Shared });
        Assert.Equal(1, (long)Assert.Single(recorder.Tracks)["context"]!["a"]!);
    }

    [Fact]
    public void CaseInsensitiveAppKey_KeepsTheCookieSessionUnderItsOwnKey()
    {
        var recorder = Captured.Configure();
        var app = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase) { ["SessionId"] = "app" };
        RudderStackAI.StartInteraction(new() { UserId = "u", Cookies = Cookies, Context = app }).End();
        var end = (JsonObject)recorder.Tracks.Last(t => (string?)t["event"] == "ai_response_received")["context"]!;
        Assert.Equal("app", (string?)end["SessionId"]);
        Assert.Equal(1700000000000, (long)end["sessionId"]!);
    }

    [Fact]
    public void ScopeView_LookupFailure_NoReadReturnsTheCookieSession()
    {
        Captured.Configure();
        var paused = RudderStackAI.StartInteraction(new() { UserId = "u", Cookies = Cookies }).Pause()!;
        var run = RudderStackAI.StartInteraction(new() { Resume = paused, Context = new ThrowingLookup(new Dictionary<string, object?> { ["a"] = 1 }) });
        using (run.Activate())
        {
            // A failed session lookup keeps the cookie out of every read; other keys read through the keys the map lists.
            var view = RudderStackAI.CurrentContext!.Context!;
            Assert.Equal("a", Assert.Single(view).Key);
            Assert.Equal("a", Assert.Single(view.Keys));
            Assert.False(view.TryGetValue("sessionId", out _));
            Assert.Equal(1, view["a"]);
        }
        run.End();
    }

    [Fact]
    public void RestoredView_LookupFailure_ReadsKeysButHidesTheCookieSession()
    {
        var recorder = Captured.Configure();
        var paused = RudderStackAI.StartInteraction(new() { UserId = "u", Cookies = Cookies, Context = new Dictionary<string, object?> { ["saved"] = 2 } }).Pause()!;
        var before = recorder.Tracks.Count;
        var run = RudderStackAI.StartInteraction(new() { Resume = paused, Context = new ThrowingLookup(new Dictionary<string, object?> { ["region"] = 1 }) });
        using (run.Activate())
        {
            var view = RudderStackAI.CurrentContext!.Context!;
            Assert.Equal(1, view["region"]);
            Assert.Equal(2.0, view["saved"]);
            RudderStackAI.TrackAction(new() { InteractionId = run.Id, ConversationId = "c", ActionType = ActionTypes.Shared });
        }
        run.End();
        // The restored run's events: a failed session lookup still keeps the cookie session out.
        Assert.All(recorder.Tracks.Skip(before), track =>
            Assert.DoesNotContain("1700000000000", track["context"]!.ToJsonString(), StringComparison.Ordinal));
    }

    private sealed class ThrowingLookup(Dictionary<string, object?> entries) : IReadOnlyDictionary<string, object?>
    {
        public object? this[string key] => entries[key];
        public IEnumerable<string> Keys => entries.Keys;
        public IEnumerable<object?> Values => entries.Values;
        public int Count => entries.Count;
        public bool ContainsKey(string key) => throw new InvalidOperationException("lookup failed");
        public bool TryGetValue(string key, out object? value) => entries.TryGetValue(key, out value);
        public IEnumerator<KeyValuePair<string, object?>> GetEnumerator() => entries.GetEnumerator();
        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }
}
