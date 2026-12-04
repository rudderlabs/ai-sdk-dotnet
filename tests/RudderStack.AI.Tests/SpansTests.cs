using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using RudderStack.AI.TestKit;
using Xunit;

namespace RudderStack.AI.Tests;

public sealed class SpansTests : IDisposable
{
    private const string EmitFixture = "emit-spans-v0.1.json";
    private const string DedupFixture = "span-dedup-v0.1.json";
    private const string KeysFixture = "span-content-keys-v0.1.json";
    private static readonly string[] CompareKeys = ["span_name", "trace_id", "span_id", "duration_ms", "status_code", "status_message"];

    public SpansTests() => RudderStackAI.ResetForTests();

    public void Dispose() => RudderStackAI.ResetForTests();

    public static TheoryData<string> EmitCases() => Names(EmitFixture);

    // The fixture's steps run inside one interaction with the fixed identity; clock and IDs go in as config.
    [Theory]
    [MemberData(nameof(EmitCases))]
    public async Task EmitSpans_Fixture(string name)
    {
        var ops = CoreOps.Registry();
        var c = Case(EmitFixture, name, ops);
        var events = await new ScenarioRunner(ops).RunAsync(EmitFixture, Wrapped(c.Json));

        var expectedSpans = c.Json.GetProperty("expected_spans").EnumerateArray().ToList();
        var spans = events.Where(e => e.Event == "ai_otel_span").ToList();
        Assert.Equal(expectedSpans.Count, spans.Count);
        for (var i = 0; i < spans.Count; i++) AssertSpan(expectedSpans[i], spans[i].Properties);

        var callIds = events.Where(e => e.Event == "ai_llm_response_received").Select(e => e.Properties["span_id"]?.GetValue<string>()).ToList();
        Assert.Equal(c.Json.GetProperty("expected_call_span_ids").EnumerateArray().Select(i => i.GetString()), callIds);
    }

    public static TheoryData<string> DedupCases() => Names(DedupFixture);

    [Theory]
    [MemberData(nameof(DedupCases))]
    public void SpanDedup_Fixture(string name)
    {
        var skip = Applicability.Check(DedupFixture, FixtureLoader.Load(DedupFixture).Cases.Single(c => c.Name == name), CoreOps.Registry());
        Assert.NotNull(skip);
        Assert.StartsWith("OpenTelemetry package not built yet", skip.Reason, StringComparison.Ordinal);
        Assert.Skip(skip.Reason);
    }

    [Fact]
    public void SpanContentKeys_Fixture()
    {
        var f = FixtureLoader.Load(KeysFixture).Document.RootElement;
        static List<string> Strings(JsonElement e) => [.. e.EnumerateArray().Select(v => v.GetString()!)];

        Assert.Equal(Strings(f.GetProperty("attributeKeys")), SpanContentKeys.AttributeKeys);
        Assert.Equal(Strings(f.GetProperty("attributePrefixes")), SpanContentKeys.AttributePrefixes);
        Assert.Equal(Strings(f.GetProperty("eventNames")), SpanContentKeys.EventNames);
        Assert.Equal(SpanContentKeys.EventNamePattern, f.GetProperty("eventNamePattern").GetString());
        Assert.Equal(Strings(f.GetProperty("toolCallAttributeKeys")), SpanContentKeys.ToolCallAttributeKeys);
        Assert.Equal(Strings(f.GetProperty("httpAttributeKeys")), SpanContentKeys.HttpAttributeKeys);
        var scoped = f.GetProperty("scopedAttributeKeys").EnumerateObject().ToDictionary(p => p.Name, p => Strings(p.Value));
        Assert.Equal(scoped.Keys.Order(), SpanContentKeys.ScopedAttributeKeys.Keys.Order());
        foreach (var (scope, keys) in scoped) Assert.Equal(keys, SpanContentKeys.ScopedAttributeKeys[scope]);
    }

    [Fact]
    public void TruncateToFit_TwentyThousandShortStrings_IsFast()
    {
        var values = Enumerable.Range(0, 20_000).Select(i => (object?)new Dictionary<string, object?> { ["stringValue"] = "row-" + i }).ToList();
        var otlp = new Dictionary<string, object?> { ["values"] = values };
        var room = JsonSerializer.SerializeToUtf8Bytes(otlp).Length + 1_000;
        values.Add(new Dictionary<string, object?> { ["stringValue"] = new string('x', 5_000) });
        var clock = Stopwatch.StartNew();

        var (truncated, fits) = SpanMessage.TruncateToFit(otlp, () => JsonSerializer.SerializeToUtf8Bytes(otlp).Length, room);

        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(2), $"took {clock.Elapsed}");
        Assert.True(truncated);
        Assert.True(fits);
    }

    [Fact]
    public void TruncateToFit_CutsLongestFirst()
    {
        static Dictionary<string, object?> Str(int n) => new() { ["stringValue"] = new string('a', n) };
        var a = Str(1000);
        var b = Str(2000);
        var otlp = new Dictionary<string, object?> { ["values"] = new List<object?> { a, b } };

        var (truncated, fits) = SpanMessage.TruncateToFit(otlp, () => JsonSerializer.SerializeToUtf8Bytes(otlp).Length, 1500);

        Assert.True(truncated && fits);
        Assert.Equal(new string('a', 1000), a["stringValue"]);
        Assert.EndsWith("...[truncated]", (string)b["stringValue"]!);
    }

    [Fact]
    public async Task SetAttributes_EnumeratorTouchingTheSameSpan_DoesNotDeadlock()
    {
        Captured.Configure(o => o.EmitSpans = true);
        var span = Start("t");
        var values = new TouchingAttributes(() => Task.Run(() => span.SetAttributes(new Dictionary<string, object?> { ["other"] = 1 }), TestContext.Current.CancellationToken).Wait(TestContext.Current.CancellationToken));

        var run = Task.Run(() => span.SetAttributes(values), TestContext.Current.CancellationToken);

        Assert.Same(run, await Task.WhenAny(run, Task.Delay(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken)));
        span.End();
    }

    private sealed class TouchingAttributes(Action touch) : IReadOnlyDictionary<string, object?>
    {
        private readonly Dictionary<string, object?> inner = new() { ["k"] = "v" };

        public IEnumerator<KeyValuePair<string, object?>> GetEnumerator()
        {
            touch();
            return inner.GetEnumerator();
        }

        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();

        public int Count => inner.Count;
        public IEnumerable<string> Keys => inner.Keys;
        public IEnumerable<object?> Values => inner.Values;
        public object? this[string key] => inner[key];
        public bool ContainsKey(string key) => inner.ContainsKey(key);
        public bool TryGetValue(string key, out object? value) => inner.TryGetValue(key, out value);
    }

    [Fact]
    public void Spans_Off_NoEvents()
    {
        var recorder = Captured.Configure();
        var interaction = RudderStackAI.StartInteraction(new() { UserId = "u" });
        var span = RudderStackAI.StartSpan(new SpanOptions { Name = "t", Operation = SpanOperation.ExecuteTool });
        span.SetAttributes(new Dictionary<string, object?> { ["k"] = "v" });
        span.End(new InvalidOperationException("x"));
        span.Dispose();
        interaction.End();

        Assert.Equal("", span.SpanId);
        Assert.Empty(Spans(recorder));
    }

    [Fact]
    public void StartSpan_NewTrace_HasW3cIdsAndNoParent()
    {
        var recorder = Captured.Configure(o => o.EmitSpans = true);
        var span = Start("t");
        span.End();

        var p = Assert.Single(Spans(recorder))["properties"]!;
        Assert.Matches("^[0-9a-f]{32}$", span.TraceId);
        Assert.Matches("^[0-9a-f]{16}$", span.SpanId);
        Assert.Equal(span.TraceId, (string?)p["trace_id"]);
        Assert.Equal(span.SpanId, (string?)p["span_id"]);
        Assert.Null(p["parent_span_id"]);
        Assert.Equal("0.1", (string?)p["schema_version"]);
        Assert.Equal("internal", (string?)p["span_kind"]);
        Assert.Equal("ok", (string?)p["status_code"]);
    }

    [Fact]
    public void StartSpan_ParentsOnW3cActivity()
    {
        var recorder = Captured.Configure(o => o.EmitSpans = true);
        using var activity = new Activity("outer").SetIdFormat(ActivityIdFormat.W3C).Start();
        var span = Start("t");
        span.End();

        var p = Assert.Single(Spans(recorder))["properties"]!;
        Assert.Equal(activity.TraceId.ToHexString(), (string?)p["trace_id"]);
        Assert.Equal(activity.SpanId.ToHexString(), (string?)p["parent_span_id"]);
    }

    [Fact]
    public void StartSpan_IgnoresHierarchicalActivity()
    {
        var recorder = Captured.Configure(o => o.EmitSpans = true);
        using var activity = new Activity("outer").SetIdFormat(ActivityIdFormat.Hierarchical).Start();
        Start("t").End();

        Assert.Null(Assert.Single(Spans(recorder))["properties"]!["parent_span_id"]);
    }

    [Fact]
    public void StartSpan_SdkParentWinsOverActivity()
    {
        var recorder = Captured.Configure(o => o.EmitSpans = true);
        using var activity = new Activity("outer").SetIdFormat(ActivityIdFormat.W3C).Start();
        var parent = Start("parent");
        var child = Start("child");
        child.End();
        parent.End();

        var spans = Spans(recorder);
        Assert.Equal(2, spans.Count);
        Assert.Equal(parent.SpanId, (string?)spans[0]["properties"]!["parent_span_id"]);
        Assert.Equal(parent.TraceId, child.TraceId);
        Assert.Equal(activity.SpanId.ToHexString(), (string?)spans[1]["properties"]!["parent_span_id"]);
    }

    [Fact]
    public void StartSpan_EndedParentIsNotCurrent()
    {
        var recorder = Captured.Configure(o => o.EmitSpans = true);
        Start("a").End();
        var next = Start("b");
        next.End();

        Assert.All(Spans(recorder), s => Assert.Null(s["properties"]!["parent_span_id"]));
        Assert.Equal(2, Spans(recorder).Select(s => (string?)s["properties"]!["trace_id"]).Distinct().Count());
    }

    [Fact]
    public async Task StartSpan_InsideInteraction_CarriesInteractionIdentity()
    {
        var recorder = Captured.Configure(o => o.EmitSpans = true);
        await RudderStackAI.RunInteractionAsync(new() { UserId = "u", ConversationId = "c" }, async interaction =>
        {
            await Task.Yield();
            Start("t").End();
            Assert.NotNull(interaction);
        });

        var span = Assert.Single(Spans(recorder));
        Assert.Equal("u", (string?)span["userId"]);
        Assert.Equal("c", (string?)span["properties"]!["conversation_id"]);
        Assert.NotNull((string?)span["properties"]!["interaction_id"]);
        Assert.Equal("tracing", (string?)span["context"]!["wrapperLibrary"]!["integration"]);
        Assert.Empty(SchemaProblems(span));
    }

    [Fact]
    public void End_IsIdempotentAndDisposeEnds()
    {
        var recorder = Captured.Configure(o => o.EmitSpans = true);
        var a = Start("a");
        a.End();
        a.End(new InvalidOperationException("late"));
        a.Dispose();
        using (Start("b"))
        {
        }

        Assert.Equal(2, Spans(recorder).Count);
        Assert.Equal("ok", (string?)Spans(recorder)[0]["properties"]!["status_code"]);
    }

    [Fact]
    public void SetAttributes_AfterEndIsIgnored_LaterValueWins()
    {
        var recorder = Captured.Configure(o => o.EmitSpans = true);
        var span = Start("t");
        span.SetAttributes(new Dictionary<string, object?> { ["custom"] = 1 });
        span.SetAttributes(new Dictionary<string, object?> { ["custom"] = 2 });
        span.End();
        span.SetAttributes(new Dictionary<string, object?> { ["custom"] = 3 });

        Assert.Equal(2, Attributes(Assert.Single(Spans(recorder)))["custom"]!.GetValue<long>());
    }

    [Fact]
    public void Content_OffDropsContentKeys_OnKeepsThemMasked()
    {
        var recorder = Captured.Configure(o => o.EmitSpans = true);
        var off = Start("t");
        off.SetAttributes(new Dictionary<string, object?> { ["input.value"] = "mail a@example.com", ["custom"] = "kept" });
        off.End();
        RudderStackAI.Configure(o => o.CaptureContent = CaptureContentPolicy.FromBoolean(true));
        var on = Start("t");
        on.SetAttributes(new Dictionary<string, object?> { ["input.value"] = "mail a@example.com" });
        on.End();

        var spans = Spans(recorder);
        Assert.False(Attributes(spans[0]).ContainsKey("input.value"));
        Assert.Equal("kept", (string?)Attributes(spans[0])["custom"]);
        Assert.Equal("mail [email]", (string?)Attributes(spans[1])["input.value"]);
    }

    [Fact]
    public void Error_StatusAndExceptionEvent_MessageOnlyWithCapture()
    {
        var recorder = Captured.Configure(o => o.EmitSpans = true);
        var off = Start("t");
        off.End(new InvalidOperationException("secret a@example.com"));
        RudderStackAI.Configure(o => o.CaptureContent = CaptureContentPolicy.FromBoolean(true));
        var on = Start("t");
        on.End(new InvalidOperationException("secret a@example.com"));

        var spans = Spans(recorder);
        Assert.All(spans, s => Assert.Equal("error", (string?)s["properties"]!["status_code"]));
        Assert.False(spans[0]["properties"]!.AsObject().ContainsKey("status_message"));
        Assert.Equal("secret [email]", (string?)spans[1]["properties"]!["status_message"]);
        var exception = Otlp(spans[1])["events"]![0]!;
        Assert.Equal("exception", (string?)exception["name"]);
        Assert.DoesNotContain("a@example.com", spans[0].ToJsonString(), StringComparison.Ordinal);
        Assert.DoesNotContain("a@example.com", spans[1].ToJsonString(), StringComparison.Ordinal);
    }

    [Fact]
    public void Oversized_IsShortenedToTheBudget()
    {
        var recorder = Captured.Configure(o =>
        {
            o.EmitSpans = true;
            o.CaptureContent = CaptureContentPolicy.FromBoolean(true);
        });
        var span = Start("t");
        span.SetAttributes(new Dictionary<string, object?> { ["input.value"] = new string('x', 120_000), ["custom"] = new string('y', 120_000) });
        span.End();

        var message = Assert.Single(Spans(recorder));
        Assert.True(Encoding.UTF8.GetByteCount(message["properties"]!.ToJsonString()) <= 32_000);
        Assert.True((bool)message["properties"]!["truncated"]!);
        Assert.EndsWith("...[truncated]", (string?)Attributes(message)["custom"], StringComparison.Ordinal);
    }

    [Fact]
    public void Spans_ConformToTheSpanSchema()
    {
        var recorder = Captured.Configure(o => o.EmitSpans = true);
        var span = Start("t");
        span.SetAttributes(new Dictionary<string, object?> { ["n"] = 1.5, ["b"] = true, ["list"] = new List<int> { 1, 2 }, ["map"] = new Dictionary<string, object?> { ["k"] = "v" } });
        span.End(new InvalidOperationException("x"));

        var message = Assert.Single(Spans(recorder));
        Assert.Empty(SchemaProblems(message));
        var attributes = Attributes(message);
        Assert.Equal(1.5, attributes["n"]!.GetValue<double>());
        Assert.True(attributes["b"]!.GetValue<bool>());
        Assert.Equal(2, attributes["list"]!.AsArray().Count);
        Assert.Equal("v", (string?)attributes["map"]!["k"]);
    }

    [Fact]
    public async Task StartSpan_OnAnotherFlow_DoesNotParentAcrossAsyncBoundaryBack()
    {
        var recorder = Captured.Configure(o => o.EmitSpans = true);
        ISpan? inner = null;
        await Task.Run(() => inner = Start("inner"));
        var outer = Start("outer");
        outer.End();
        inner!.End();

        Assert.All(Spans(recorder), s => Assert.Null(s["properties"]!["parent_span_id"]));
    }

    private static ISpan Start(string name) => RudderStackAI.StartSpan(new SpanOptions { Name = name, Operation = SpanOperation.ExecuteTool });

    private static List<JsonObject> Spans(Testing.Recorder recorder) =>
        [.. recorder.Tracks.Where(t => (string?)t["event"] == "ai_otel_span")];

    private static JsonNode Otlp(JsonObject message) =>
        message["properties"]!["otlp"]!["resourceSpans"]![0]!["scopeSpans"]![0]!["spans"]![0]!;

    private static JsonObject Attributes(JsonObject message) => Decode(Otlp(message)["attributes"]!.AsArray());

    private static List<string> SchemaProblems(JsonObject message) => [.. SchemaValidator.Errors(message)];

    private static JsonObject Decode(JsonArray keyValues)
    {
        var result = new JsonObject();
        foreach (var kv in keyValues) result[(string)kv!["key"]!] = Any(kv["value"]!);
        return result;
    }

    private static JsonNode? Any(JsonNode value)
    {
        var o = value.AsObject();
        if (o["stringValue"] is { } s) return s.DeepClone();
        if (o["intValue"] is { } i) return JsonValue.Create(long.Parse((string)i!, System.Globalization.CultureInfo.InvariantCulture));
        if (o["doubleValue"] is { } d) return d.DeepClone();
        if (o["boolValue"] is { } b) return b.DeepClone();
        if (o["arrayValue"] is { } a) return new JsonArray([.. a["values"]!.AsArray().Select(v => Any(v!))]);
        if (o["kvlistValue"] is { } k) return Decode(k["values"]!.AsArray());
        return null;
    }

    private static void AssertSpan(JsonElement expected, JsonObject recorded)
    {
        var actual = recorded;
        foreach (var key in CompareKeys)
        {
            if (!expected.TryGetProperty(key, out var want)) continue;
            Assert.True(Same(JsonNode.Parse(want.GetRawText()), actual[key]), $"{key}: expected {want.GetRawText()}, got {actual[key]?.ToJsonString()}");
        }
        var parent = expected.GetProperty("parent_span_id");
        Assert.Equal(parent.ValueKind == JsonValueKind.Null ? null : parent.GetString(), (string?)actual["parent_span_id"]);
        var attributes = Decode(actual["otlp"]!["resourceSpans"]![0]!["scopeSpans"]![0]!["spans"]![0]!["attributes"]!.AsArray());
        foreach (var want in expected.GetProperty("attributes").EnumerateObject())
        {
            Assert.True(
                Same(JsonNode.Parse(want.Value.GetRawText()), attributes[want.Name]),
                $"attribute {want.Name}: expected {want.Value.GetRawText()}, got {attributes[want.Name]?.ToJsonString()}");
        }
    }

    // Deep equality with numbers compared by value: the SDK may build 10 as a double.
    private static bool Same(JsonNode? expected, JsonNode? actual) => (expected, actual) switch
    {
        (JsonObject e, JsonObject a) => e.Count == a.Count && e.All(p => a.ContainsKey(p.Key) && Same(p.Value, a[p.Key])),
        (JsonArray e, JsonArray a) => e.Count == a.Count && e.Zip(a).All(p => Same(p.First, p.Second)),
        (JsonValue e, JsonValue a) when e.TryGetValue<double>(out var x) && a.TryGetValue<double>(out var y) => x == y,
        _ => JsonNode.DeepEquals(expected, actual),
    };

    // The case with its clock and IDs as config and its steps inside the fixed-identity interaction.
    private static FixtureCase Wrapped(JsonElement c)
    {
        var config = JsonNode.Parse(c.GetProperty("config").GetRawText())!.AsObject();
        config["clock"] = JsonNode.Parse(c.GetProperty("clock").GetRawText());
        config["ids"] = JsonNode.Parse(c.GetProperty("ids").GetRawText());
        var wrapped = new JsonObject
        {
            ["name"] = c.GetProperty("name").GetString(),
            ["config"] = config,
            ["steps"] = new JsonArray(new JsonObject
            {
                ["op"] = "interaction",
                ["expect_error"] = true,
                ["options"] = new JsonObject { ["user_id"] = "u", ["interaction_id"] = "fixture-interaction", ["conversation_id"] = "fixture-conversation" },
                ["steps"] = JsonNode.Parse(c.GetProperty("steps").GetRawText()),
            }),
        };
        return FixtureLoader.Parse("wrapped.json", new JsonObject { ["scenarios"] = new JsonArray(wrapped) }.ToJsonString()).Cases.Single();
    }

    private static TheoryData<string> Names(string fixture) => [.. FixtureLoader.Load(fixture).Cases.Select(c => c.Name)];

    private static FixtureCase Case(string fixture, string name, OpRegistry ops)
    {
        var c = FixtureLoader.Load(fixture).Cases.Single(x => x.Name == name);
        if (Applicability.Check(fixture, c, ops) is { } skip) Assert.Skip(skip.Reason);
        return c;
    }
}
