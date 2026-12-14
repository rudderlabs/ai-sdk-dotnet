extern alias Rudder;

using System.Globalization;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Newtonsoft.Json;
using RudderStack.AI.Testing;
using RudderStack.AI.TestKit;
using Rudder::RudderStack;
using Rudder::RudderStack.Model;
using Xunit;

namespace RudderStack.AI.Tests;

public sealed class EmitTests : IDisposable
{
    // As long as the UUID v4 interaction_id the fixtures were recorded with, so sizes match.
    private const string Uuid = "0b0e7a1c-7d2f-4c55-9a38-5f7e8c1d2e3f";
    private static readonly DateTimeOffset At = new(2026, 12, 3, 10, 0, 0, TimeSpan.Zero);
    private readonly List<string> warnings = [];
    private readonly List<string> debug = [];

    public EmitTests()
    {
        RudderStackAI.ResetForTests();
        Warnings.Sink = warnings.Add;
        DebugLog.Sink = debug.Add;
    }

    public void Dispose() => RudderStackAI.ResetForTests();

    // --- context and identity

    [Fact]
    public void Emit_SetsWrapperLibraryAndNeverLibrary()
    {
        var recorder = Configured();
        var app = new JsonObject { ["library"] = new JsonObject { ["name"] = "app-lib" }, ["app"] = new JsonObject { ["build"] = "7" } };

        Emitter.Emit(Envelope(appContext: app), default);

        var track = RecordedTrack.FromWire(recorder.Tracks.Single());
        var expected = JsonNode.Parse($$"""
            {
              "library": { "name": "RudderAnalytics.NET", "version": "{{RudderAnalytics.VERSION}}" },
              "app": { "build": "7" },
              "wrapperLibrary": { "name": "ai-sdk-dotnet", "version": "{{RudderStackAI.Version}}", "specVersion": "0.4.0", "integration": "manual" }
            }
            """);
        Assert.True(JsonNode.DeepEquals(expected, track.Context), track.Context.ToJsonString());
        Assert.Equal(("u1", null, "ai_user_action", "2026-12-03T10:00:00.0000000Z"), (track.UserId, track.AnonymousId, track.Event, track.Timestamp));
        Assert.True(JsonNode.DeepEquals(new JsonObject { ["interaction_id"] = "i1" }, track.Properties));
        Assert.Empty(warnings);
    }

    [Fact]
    public void Emit_NoIdentity_UsesSystemAnonymousId()
    {
        var recorder = Configured();

        Emitter.Emit(Envelope(userId: null, integration: ""), default);
        Emitter.Emit(Envelope(userId: "", anonymousId: "anon_1"), default);

        var tracks = recorder.Tracks.Select(RecordedTrack.FromWire).ToList();
        Assert.Equal((null, "ai_system"), (tracks[0].UserId, tracks[0].AnonymousId));
        Assert.Equal("manual", tracks[0].Context["wrapperLibrary"]!["integration"]!.GetValue<string>());
        Assert.Equal((null, "anon_1"), (tracks[1].UserId, tracks[1].AnonymousId));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Emit_OuterWrapperLibraryNested(bool separateOuter)
    {
        var recorder = Configured();
        var outer = new JsonObject { ["name"] = "outer-lib", ["version"] = "9.9.9" };
        var app = new JsonObject { ["app"] = new JsonObject { ["build"] = "7" } };
        if (!separateOuter) app["wrapperLibrary"] = outer;

        Emitter.Emit(Envelope(appContext: app, integration: "openai", outer: separateOuter ? outer : null), default);

        var context = RecordedTrack.FromWire(recorder.Tracks.Single()).Context;
        var expected = JsonNode.Parse($$"""
            {
              "name": "ai-sdk-dotnet", "version": "{{RudderStackAI.Version}}", "specVersion": "0.4.0", "integration": "openai",
              "wrapperLibrary": { "name": "outer-lib", "version": "9.9.9" }
            }
            """);
        Assert.True(JsonNode.DeepEquals(expected, context["wrapperLibrary"]), context.ToJsonString());
        Assert.Equal("7", context["app"]!["build"]!.GetValue<string>());
    }

    [Fact]
    public void Emit_NoClient_WarnsOnceAndDrops()
    {
        Emitter.Emit(Envelope(), default);
        Emitter.Emit(Envelope(), default);

        Assert.Equal(["[rudderstack-ai] no RudderStack client configured (RudderStackAI.Configure(o => o.Analytics = client)); AI events are dropped"], warnings);
    }

    [Fact]
    public void Emit_ResolvesInteractionThenContextThenIntegrationThenConfigured()
    {
        var configured = Configured();
        var (interaction, context, integration) = (new Recorder(), new Recorder(), new Recorder());

        Emitter.Emit(Envelope(), new EmitSource(interaction, context, integration));
        Emitter.Emit(Envelope(), new EmitSource(null, context, integration));
        Emitter.Emit(Envelope(), new EmitSource(null, null, integration));
        Emitter.Emit(Envelope(), default);

        Assert.Equal([1, 1, 1, 1], new[] { interaction, context, integration, configured }.Select(r => r.Tracks.Count));
    }

    [Fact]
    public void Emit_ClientTrackThrows_WarnsOnceWithTypeOnly()
    {
        var client = new TestClient { OnTrack = () => throw new InvalidOperationException("sk_live_secret") };
        RudderStackAI.Configure(o => o.Analytics = client);

        Emitter.Emit(Envelope(), default);
        Emitter.Emit(Envelope(), default);

        Assert.Equal(["[rudderstack-ai] RudderStack client Track failed (System.InvalidOperationException); events may be lost"], warnings);
        Assert.False(FlushCoordinator.Unflushed);
    }

    [Fact]
    public void Emit_ContextGetter_RunsOnce_SnapshotIsWhatIsSent()
    {
        var recorder = Configured();
        var page = new CountingValue();
        var app = new JsonObject { ["page"] = JsonValue.Create(page) };
        // Over budget, so the message is measured and refitted several times.
        var properties = new JsonObject { ["interaction_id"] = "i1", ["response_text"] = new string('r', 31_000) };

        Emitter.Emit(Envelope("ai_response_received", properties, app), default);

        Assert.Equal(1, page.Reads);
        var track = RecordedTrack.FromWire(recorder.Tracks.Single());
        Assert.Equal("read-1", track.Context["page"]!["Value"]!.GetValue<string>());
        Assert.False(track.Properties.ContainsKey("response_text"));
    }

    [Fact]
    public void Emit_UnserializableMessage_DroppedWarningNamesEventOnly()
    {
        var recorder = Configured();
        var properties = new JsonObject { ["interaction_id"] = "i1", ["bad"] = JsonValue.Create(new ThrowingValue()) };

        Emitter.Emit(Envelope("ai_response_received", properties), default);

        Assert.Empty(recorder.Tracks);
        Assert.Equal(["[rudderstack-ai] ai_response_received could not be serialized; dropped it"], warnings);
        Assert.DoesNotContain(debug, line => line.Contains("sk_live", StringComparison.Ordinal));
    }

    [Fact]
    public void Emit_UnserializableAppContext_SentWithoutIt()
    {
        var recorder = Configured();
        var app = new JsonObject { ["bad"] = JsonValue.Create(new ThrowingValue()), ["wrapperLibrary"] = new JsonObject { ["name"] = "outer" } };

        Emitter.Emit(Envelope(appContext: app), default);

        var context = RecordedTrack.FromWire(recorder.Tracks.Single()).Context;
        Assert.Equal(["library", "wrapperLibrary"], context.Select(p => p.Key));
        Assert.Null(context["wrapperLibrary"]!["wrapperLibrary"]);
        Assert.Empty(warnings);
    }

    // --- size fitting

    [Theory]
    [InlineData("event_size_cjk_answer")]
    [InlineData("event_size_emoji_answer_cjk_history")]
    public void Fit_OversizePropertiesTrimmedInNodeOrder(string scenario)
    {
        // The per-call event as the fixture expects it, and as recorded before trimming.
        var c = FixtureLoader.Load("conformance-v0.4.json").Cases.Single(x => x.Name == scenario).Json;
        var expected = c.GetProperty("expected").EnumerateArray().Single(e => e.GetProperty("event").GetString() == "ai_llm_response_received");
        var call = c.GetProperty("steps")[0].GetProperty("steps").EnumerateArray().Single(s => s.GetProperty("op").GetString() == "record_call");
        var want = JsonNode.Parse(expected.GetProperty("properties").GetRawText())!.AsObject();
        want["interaction_id"] = Uuid;
        var untrimmed = (JsonObject)want.DeepClone();
        untrimmed.Remove("input_truncated");
        untrimmed["input_messages"] = JsonNode.Parse(call.GetProperty("input_messages").GetRawText());
        untrimmed["output_text"] = call.GetProperty("output_text").GetString();

        var fitted = EventFitter.FitProperties("ai_llm_response_received", Clr(untrimmed));

        var actual = ToNode(fitted);
        Assert.True(JsonNode.DeepEquals(want, actual), Shape(want) + " != " + Shape(actual));
        Assert.Equal(["[rudderstack-ai] ai_llm_response_received was over 30000 bytes; trimmed it"], warnings);
    }

    [Fact]
    public void Fit_OversizeProperties_DropOrder()
    {
        var p = Clr(new JsonObject { ["interaction_id"] = Uuid, ["prompt_text"] = new string('p', 16_000), ["response_text"] = new string('r', 16_000) });
        Assert.Equal(["interaction_id", "prompt_text"], EventFitter.FitProperties("ai_response_received", p).Keys);

        p = Clr(new JsonObject { ["interaction_id"] = Uuid, ["prompt_text"] = new string('p', 31_000), ["response_text"] = "ok" });
        Assert.Equal(["interaction_id"], EventFitter.FitProperties("ai_response_received", p).Keys);

        // Output that overflows on its own goes before the input is touched.
        p = Clr(new JsonObject
        {
            ["input_messages"] = JsonNode.Parse("""[{ "role": "user", "parts": [{ "type": "text", "content": "Q" }] }]"""),
            ["output_text"] = new string('o', 31_000),
        });
        Assert.Equal(["input_messages"], EventFitter.FitProperties("ai_llm_response_received", p).Keys);

        p = Clr(new JsonObject { ["action_details"] = new JsonObject { ["action_type"] = "x", ["feedback_text"] = new string('f', 31_000) } });
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse("""{ "action_details": { "action_type": "x" } }"""), ToNode(EventFitter.FitProperties("ai_user_action", p))));

        var entries = new JsonArray([.. Enumerable.Range(0, 400).Select(i => (JsonNode)new JsonObject { ["tool_name"] = $"tool_{i:D3}_" + new string('t', 80) })]);
        p = Clr(new JsonObject { ["tool_breakdown"] = entries, ["usage_breakdown"] = new JsonArray(new JsonObject { ["model"] = "m" }) });
        var fitted = EventFitter.FitProperties("ai_response_received", p);
        var kept = (List<object?>)fitted["tool_breakdown"]!;
        Assert.InRange(JsonBytes.Of(fitted), 30_000 - 120, 30_000);
        Assert.Equal("tool_000_" + new string('t', 80), ((IDictionary<string, object?>)kept[0]!)["tool_name"]);
        Assert.Single((List<object?>)fitted["usage_breakdown"]!);
    }

    [Fact]
    public void Fit_OversizeRequestedFields_DroppedAndElicitationKept()
    {
        // JSON escapes U+0001 to six bytes: 100 such names are over the budget.
        var names = new JsonArray([.. Enumerable.Range(0, 100).Select(i => (JsonNode)i.ToString(CultureInfo.InvariantCulture).PadRight(64, '\u0001'))]);
        var p = Clr(new JsonObject { ["elicitation_action"] = "decline", ["requested_fields"] = names });
        Assert.Equal(["elicitation_action"], EventFitter.FitProperties("mcp_elicitation_completed", p).Keys);
    }

    [Fact]
    public void Fit_CustomRequestedFieldsOnAnotherEvent_Kept()
    {
        var p = Clr(new JsonObject { ["requested_fields"] = new JsonArray("kept"), ["action_details"] = new JsonObject { ["feedback_text"] = new string('x', 40_000) } });
        var fitted = EventFitter.FitProperties("ai_feedback_submitted", p);
        Assert.Equal(["requested_fields", "action_details"], fitted.Keys);
        Assert.Empty((Dictionary<string, object?>)fitted["action_details"]!);
    }

    [Fact]
    public void Fit_OversizeAppContext_KeepsWrapperLibrary()
    {
        var recorder = Configured();
        var app = new JsonObject { ["blob"] = new string('b', 33_000), ["wrapperLibrary"] = new JsonObject { ["name"] = "outer-lib", ["version"] = "9.9.9" } };
        var properties = new JsonObject { ["interaction_id"] = "i1", ["response_text"] = new string('r', 20_000) };

        Emitter.Emit(Envelope("ai_response_received", properties, app), default);

        var track = RecordedTrack.FromWire(recorder.Tracks.Single());
        Assert.Equal(["library", "wrapperLibrary"], track.Context.Select(p => p.Key));
        Assert.Equal("outer-lib", track.Context["wrapperLibrary"]!["wrapperLibrary"]!["name"]!.GetValue<string>());
        // The context's room fits the properties untrimmed.
        Assert.Equal(20_000, track.Properties["response_text"]!.GetValue<string>().Length);
    }

    [Fact]
    public void Fit_MessageOverBudget_TrimsPropertiesBeforeDroppingAppContext()
    {
        var recorder = Configured();
        var app = new JsonObject { ["page"] = new JsonObject { ["title"] = new string('t', 3_000) } };
        var properties = new JsonObject { ["interaction_id"] = "i1", ["prompt_text"] = "Q", ["response_text"] = new string('r', 29_000) };

        Emitter.Emit(Envelope("ai_response_received", properties, app), default);

        var track = RecordedTrack.FromWire(recorder.Tracks.Single());
        Assert.Equal(3_000, track.Context["page"]!["title"]!.GetValue<string>().Length);
        Assert.Equal(["interaction_id", "prompt_text"], track.Properties.Select(p => p.Key));
        Assert.Equal(["[rudderstack-ai] ai_response_received was over 32 KiB; trimmed it"], warnings);
    }

    // SDK-7235: an outer wrapperLibrary too large to send goes too, after the rest of the app context (Node's order);
    // ours stays, so the event still names the SDK.
    [Fact]
    public void Fit_OversizeOuterWrapperLibrary_Documented()
    {
        var recorder = Configured();
        var outer = new JsonObject { ["name"] = "outer-lib", ["version"] = new string('9', 33_000) };
        var app = new JsonObject { ["app"] = new JsonObject { ["build"] = "7" }, ["wrapperLibrary"] = outer };

        Emitter.Emit(Envelope(appContext: app, integration: "openai"), default);

        var context = RecordedTrack.FromWire(recorder.Tracks.Single()).Context;
        var expected = JsonNode.Parse($$"""
            { "name": "ai-sdk-dotnet", "version": "{{RudderStackAI.Version}}", "specVersion": "0.4.0", "integration": "openai" }
            """);
        Assert.Equal(["library", "wrapperLibrary"], context.Select(p => p.Key));
        Assert.True(JsonNode.DeepEquals(expected, context["wrapperLibrary"]), context.ToJsonString());
    }

    [Fact]
    public void Fit_UntrimmableOversize_DroppedWithWarning()
    {
        var recorder = Configured();
        var properties = new JsonObject { ["interaction_id"] = "i1", ["custom"] = new string('c', 33_000) };

        Emitter.Emit(Envelope("ai_response_received", properties), default);
        Emitter.Emit(Envelope("ai_response_received", properties), default);

        Assert.Empty(recorder.Tracks);
        Assert.Contains("[rudderstack-ai] ai_response_received was over 32 KiB after trimming; dropped it", warnings);
        Assert.Single(warnings, w => w.Contains("dropped it", StringComparison.Ordinal));
    }

    [Fact]
    public void ClientEnvelopeSize_Utf8BytesAtLeastClientMeasure()
    {
        var random = new Random(7403);
        for (var i = 0; i < 50; i++)
        {
            var ascii = i < 10;
            var properties = Generate(random, ascii, depth: 0);
            var context = WrapperLibrary.MessageContext(Generate(random, ascii, depth: 1), "manual", null);
            var userId = i % 3 == 0 ? null : Text(random, ascii, 12);
            var anonymousId = userId is null ? "ai_system" : null;
            var draft = new MessageDraft(userId, anonymousId, "ai_response_received", properties, context, At.UtcDateTime);

            var ours = ClientEnvelopeSize.Measure(draft);
            var client = ClientMeasure(userId, "ai_response_received", properties, Options(anonymousId, context));

            if (ascii) Assert.Equal(client, ours);
            else Assert.True(ours >= client, $"payload {i}: ours {ours} < client {client}");
        }
    }

    [Theory]
    [InlineData("ascii")]
    [InlineData("cjk")]
    [InlineData("emoji")]
    public void ClientEnvelopeSize_FittedEventNeverOverClientLimit(string script)
    {
        var client = new TestClient();
        RudderStackAI.Configure(o => o.Analytics = client);
        var unit = script switch { "cjk" => "漢", "emoji" => "😀", _ => "a" };
        var entries = new JsonArray([.. Enumerable.Range(0, 300).Select(i => (JsonNode)new JsonObject { ["tool_name"] = string.Concat(Enumerable.Repeat(unit, 200)) + i })]);
        var app = new JsonObject { ["page"] = new JsonObject { ["title"] = string.Concat(Enumerable.Repeat(unit, 700)) } };

        Emitter.Emit(Envelope("ai_response_received", new JsonObject { ["interaction_id"] = Uuid, ["tool_breakdown"] = entries }, app), default);

        var (userId, ev, properties, options) = client.Tracks.Single();
        // Trimmed close to the limit in UTF-8 bytes, so under the client's own limit in UTF-16 units.
        var sent = new MessageDraft(userId, options!.AnonymousId, ev, (Dictionary<string, object?>)(object)properties!, options.Context, options.Timestamp!.Value);
        Assert.InRange(ClientEnvelopeSize.Measure(sent), 28_000, EventFitter.MaxMessageBytes - 1);
        Assert.InRange(ClientMeasure(userId, ev, properties!, options), 0, 32 * 1024);
        Assert.NotNull(((IDictionary<string, object>)options.Context)["page"]);
    }

    // --- Recorder and TestKit

    [Fact]
    public void Recorder_WritesJsonlAndMapsOntoRecordedTrack()
    {
        var path = Path.Combine(Path.GetTempPath(), $"rudderstack-ai-recorder-{Guid.NewGuid():N}.jsonl");
        File.WriteAllText(path, """{"type":"track","event":"earlier"}""");
        try
        {
            var recorder = new Recorder(path);
            RudderStackAI.Configure(o => o.Analytics = recorder);

            Emitter.Emit(Envelope(properties: new JsonObject { ["interaction_id"] = "i1", ["text"] = "日本😀" }), default);

            var lines = File.ReadAllLines(path);
            Assert.Equal(2, lines.Length);
            Assert.Contains("\"text\":\"日本😀\"", lines[1], StringComparison.Ordinal);
            var wire = JsonNode.Parse(lines[1])!.AsObject();
            Assert.True(JsonNode.DeepEquals(wire, recorder.Tracks.Single()));
            Assert.Equal("track", wire["type"]!.GetValue<string>());
            var track = RecordedTrack.FromWire(wire);
            Assert.Equal(("u1", null, "ai_user_action", "日本😀"), (track.UserId, track.AnonymousId, track.Event, track.Properties["text"]!.GetValue<string>()));
            Assert.DoesNotContain(SchemaValidator.Errors(track.ToWire()), e => e.Contains("wrapperLibrary", StringComparison.Ordinal));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void Recorder_TrackWithoutIdentity_ThrowsLikeTheClient_OtherCallsUnsupported()
    {
        var recorder = new Recorder();

        Assert.Throws<InvalidOperationException>(() => recorder.Track(null!, "e"));
        Assert.Throws<InvalidOperationException>(() => recorder.Track("u", ""));
        Assert.Throws<NotSupportedException>(() => recorder.Identify("u", new Dictionary<string, object>()));
        Assert.Throws<NotSupportedException>(() => recorder.Page("u", "home"));
        recorder.Flush();
        recorder.Track("u", "e");
        Assert.Single(recorder.Tracks);
    }

    [Theory]
    [MemberData(nameof(QueueFullCases))]
    public void ClientQueueFull_Fixture(string name)
    {
        var c = FixtureLoader.Load("client-queue-full-v0.1.json").Cases.Single(x => x.Name == name);

        var skip = Applicability.Check("client-queue-full-v0.1.json", c, new OpRegistry());

        Assert.NotNull(skip);
        Assert.Skip(skip.Reason);
    }

    public static TheoryData<string> QueueFullCases()
    {
        var names = FixtureLoader.Load("client-queue-full-v0.1.json").Cases.Select(c => c.Name).ToList();
        Assert.NotEmpty(names);
        return [.. names];
    }

    [Fact]
    public void SkipList_WholeFixtureEntry_SkipsEveryCase()
    {
        var c = FixtureLoader.Parse("t.json", """{ "cases": [{ "name": "a" }, { "name": "b" }] }""").Cases;
        SkipEntry[] skips = [new("t.json", SkipEntry.AnyCase, "platform limit")];

        Assert.All(c, x => Assert.Equal("platform limit", Applicability.Check("t.json", x, new OpRegistry(), skips)?.Reason));
        Assert.Null(Applicability.Check("u.json", c[0], new OpRegistry(), skips));
        Assert.Equal(["gone.json / *: no such fixture"], Applicability.StaleEntries([new("gone.json", SkipEntry.AnyCase, "x")]));
    }

    // --- helpers

    private static Recorder Configured()
    {
        var recorder = new Recorder();
        RudderStackAI.Configure(o => o.Analytics = recorder);
        return recorder;
    }

    private static TrackEnvelope Envelope(
        string ev = "ai_user_action",
        JsonObject? properties = null,
        JsonObject? appContext = null,
        string? userId = "u1",
        string? anonymousId = null,
        string integration = "manual",
        JsonObject? outer = null) =>
        new(ev, properties ?? new JsonObject { ["interaction_id"] = "i1" }, appContext, userId, anonymousId, At, integration, outer);

    private static Dictionary<string, object?> Clr(JsonObject o)
    {
        using var document = JsonDocument.Parse(o.ToJsonString());
        return (Dictionary<string, object?>)JsonTree.FromElement(document.RootElement)!;
    }

    private static JsonNode ToNode(object? clr) => JsonNode.Parse(JsonConvert.SerializeObject(clr))!;

    // Keys and string lengths, for a readable failure.
    private static string Shape(JsonNode? node) => node switch
    {
        JsonObject o => "{" + string.Join(",", o.Select(p => p.Key + ":" + Shape(p.Value))) + "}",
        JsonArray a => "[" + string.Join(",", a.Select(Shape)) + "]",
        JsonValue v when v.GetValueKind() == JsonValueKind.String => "s" + v.GetValue<string>().Length,
        _ => node?.ToJsonString() ?? "null",
    };

    private static RudderOptions Options(string? anonymousId, RudderContext context)
    {
        var options = new RudderOptions().SetTimestamp(At.UtcDateTime).SetContext(context);
        return anonymousId is null ? options : options.SetAnonymousId(anonymousId);
    }

    // The client's own size check, through reflection: JsonConvert.SerializeObject(action).Length.
    private static int ClientMeasure(string? userId, string ev, object properties, RudderOptions options)
    {
        var assembly = typeof(Track).Assembly;
        var track = Activator.CreateInstance(
            typeof(Track), BindingFlags.NonPublic | BindingFlags.Instance, null, [userId, ev, properties, options], CultureInfo.InvariantCulture)!;
        var calculate = assembly.GetType("RudderStack.Flush.ActionSizeCalculator")!.GetMethod("Calculate", BindingFlags.Public | BindingFlags.Static)!;
        return (int)calculate.Invoke(null, [track])!;
    }

    private static Dictionary<string, object?> Generate(Random random, bool ascii, int depth)
    {
        var o = new Dictionary<string, object?>();
        var keys = random.Next(1, 6);
        for (var k = 0; k < keys; k++)
        {
            o[Text(random, ascii, random.Next(1, 10)) + k] = random.Next(6) switch
            {
                0 => Text(random, ascii, random.Next(0, 400)),
                1 => (long)random.Next(-1000, 1000),
                2 => random.NextDouble() * 1000,
                3 => random.Next(2) == 0,
                4 when depth < 3 => Generate(random, ascii, depth + 1),
                _ => new List<object?> { Text(random, ascii, 20), null, (long)k },
            };
        }
        return o;
    }

    private static string Text(Random random, bool ascii, int length)
    {
        string[] pool = ascii
            ? ["a", "Z", "0", " ", "\"", "\\", "\n", "<", "&", "\u0001"]
            : ["a", "é", "漢", "字", "😀", "👍🏽", "\"", "\n", "ß", "\u2028", "\u0001"];
        var text = new StringBuilder();
        for (var i = 0; i < length; i++) text.Append(pool[random.Next(pool.Length)]);
        return text.ToString();
    }

    private sealed class CountingValue
    {
        public int Reads { get; private set; }

        public string Value => $"read-{++Reads}";
    }

    private sealed class ThrowingValue
    {
        public string Value { get => throw new InvalidOperationException(field); } = "sk_live_secret";
    }
}
