using System.Globalization;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using RudderStack.AI.TestKit;
using Xunit;

namespace RudderStack.AI.Tests;

public sealed class ValueCaptureTests : IDisposable
{
    private const string BudgetFixture = "capture-budget-v0.1.json";
    private const string CyclesFixture = "app-value-cycles-v0.1.json";
    private static readonly JsonSerializerOptions Deep = new() { MaxDepth = 256 };

    public ValueCaptureTests()
    {
        RudderStackAI.ResetForTests();
        CountingConverter.Writes = 0;
    }

    public void Dispose() => RudderStackAI.ResetForTests();

    // --- shared fixtures

    public static TheoryData<string, string> BudgetCases()
    {
        var fixture = FixtureLoader.Load(BudgetFixture);
        var data = new TheoryData<string, string>();
        foreach (var c in fixture.Cases) data.Add("cases", c.Name);
        foreach (var c in fixture.Section("result_size_cases")) data.Add("result_size_cases", c.Name);
        return data;
    }

    [Theory]
    [MemberData(nameof(BudgetCases))]
    public void CaptureBudget_Fixture(string section, string name)
    {
        var fixture = FixtureLoader.Load(BudgetFixture);
        var main = section == "cases";
        var c = (main ? fixture.Cases : fixture.Section(section)).Single(x => x.Name == name);
        if (Applicability.Check(BudgetFixture, c, new OpRegistry(), section: main ? null : section) is { } skip) Assert.Skip(skip.Reason);
        if (!main)
        {
            Assert.Equal(c.Json.GetProperty("result_size_bytes").GetInt64(), ToolResultSize(BuildShared(c.Json.GetProperty("input"))));
            return;
        }
        Assert.Equal(CaptureBudget.MaxNodes, fixture.Document.RootElement.GetProperty("max_nodes").GetInt32());

        var captured = ValueCapture.Capture(BuildShared(c.Json.GetProperty("input")), new CaptureBudget());

        Assert.NotNull(captured);
        if (c.Json.TryGetProperty("expected", out var expected))
        {
            Assert.Equal(JsonSerializer.Serialize(BuildShared(expected), Deep), captured.ToJsonString(Deep));
            return;
        }
        Assert.Equal(c.Json.GetProperty("expected_nodes").GetInt32(), Count(captured));
        var sha = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Canonical(captured))));
        Assert.Equal(c.Json.GetProperty("expected_sha256").GetString(), sha, ignoreCase: true);
    }

    public static TheoryData<string> CycleCases() => [.. FixtureLoader.Load(CyclesFixture).Cases.Select(c => c.Name)];

    // The map-level rule both targets share; Tasks 9 and 10 run the targets end to end (context needs pause/resume).
    [Theory]
    [MemberData(nameof(CycleCases))]
    public void AppValueCycles_Fixture(string name)
    {
        var fixture = FixtureLoader.Load(CyclesFixture);
        var c = fixture.Cases.Single(x => x.Name == name);
        if (Applicability.Check(CyclesFixture, c, new OpRegistry()) is { } skip) Assert.Skip(skip.Reason);
        Assert.Equal(ValueCapture.MaxDepth, fixture.Document.RootElement.GetProperty("max_depth").GetInt32());
        var input = (Dictionary<string, object?>)BuildApp(c.Json.GetProperty("input"), [], [])!;
        var expected = BuildApp(c.Json.GetProperty("expected"), [], []);

        var sent = ValueCapture.AppMap(input);

        Assert.Equal(JsonSerializer.Serialize(expected, Deep), sent.ToJsonString(Deep));
        Assert.Equal(["context", "extra_properties"], fixture.Document.RootElement.GetProperty("targets").EnumerateArray().Select(t => t.GetString()));

        // Both targets through real events; the snapshot's JSON round trip of the context target is Task 10's.
        var recorder = Captured.Configure(o => o.EmitLlmCalls = true);
        var interaction = RudderStackAI.StartInteraction(new() { UserId = "u", Context = input });
        interaction.RecordCall(new LlmCall { Provider = "openai", Model = "m" });
        interaction.End(new EndOptions { Status = "paused", ExtraProperties = input });
        interaction.End(new EndOptions { ExtraProperties = input });
        var json = JsonSerializer.Serialize(expected, Deep);
        Assert.Equal(4, recorder.Tracks.Count);
        foreach (var track in recorder.Tracks)
        {
            var context = track["context"]!.AsObject();
            context.Remove("library");
            context.Remove("wrapperLibrary");
            Assert.Equal(json, context.ToJsonString(Deep));
        }
        foreach (var p in recorder.Named("ai_response_received"))
        {
            foreach (var (key, value) in JsonNode.Parse(json)!.AsObject()) Assert.True(JsonNode.DeepEquals(value, p[key]), key);
        }
    }

    // Each level references the next twice and the leaf is cyclic: 2^30 places, so only the value bound keeps it fast.
    [Fact]
    public void AppMap_SharedGraph_ReturnsQuickly()
    {
        var leaf = new Dictionary<string, object?> { ["x"] = 1 };
        leaf["self"] = leaf;
        object level = leaf;
        for (var k = 0; k < 30; k++) level = new Dictionary<string, object?> { ["a"] = level, ["b"] = level };
        var app = new Dictionary<string, object?> { ["keep"] = "x", ["graph"] = level };
        var recorder = Captured.Configure(o => o.EmitLlmCalls = true);
        var watch = System.Diagnostics.Stopwatch.StartNew();

        var interaction = RudderStackAI.StartInteraction(new() { UserId = "u", Context = app });
        interaction.RecordCall(new LlmCall { Provider = "openai", Model = "m" });
        interaction.End(new EndOptions { ExtraProperties = app });

        Assert.InRange(watch.Elapsed, TimeSpan.Zero, TimeSpan.FromSeconds(5));
        Assert.Equal(["ai_user_prompt_created", "ai_llm_response_received", "ai_response_received"], recorder.Tracks.Select(t => (string?)t["event"]));
    }

    // The map's own values count, entries keep rejects do not, and the map itself is not one of the values.
    [Fact]
    public void AppMap_OverMaxNodes_KeepsMaxNodesValues()
    {
        var map = new Dictionary<string, object?> { ["skip"] = 0 };
        for (var i = 0; i <= CaptureBudget.MaxNodes; i++) map["k" + i] = i;

        var seen = 0;
        var sent = ValueCapture.AppMap(map, key => { seen++; return key != "skip"; });

        Assert.Equal(CaptureBudget.MaxNodes, sent.Count);
        Assert.False(sent.ContainsKey("k" + CaptureBudget.MaxNodes));
        // The walk stops at the bound: no key past it is read.
        Assert.Equal(CaptureBudget.MaxNodes + 1, seen);
    }

    [Fact]
    public void AppMap_NestedValueSpendsTheBound_ReadsNoFurtherEntry()
    {
        var read = 0;
        IEnumerable<KeyValuePair<string, object?>> Entries()
        {
            read++;
            yield return new("list", Enumerable.Range(0, CaptureBudget.MaxNodes).Cast<object?>().ToList());
            // Keys keep rejects are free, but none past a spent bound is read.
            for (var i = 0; i < 10; i++)
            {
                read++;
                yield return new("rejected" + i, i);
            }
        }

        var sent = ValueCapture.AppMap(Entries(), key => !key.StartsWith("rejected", StringComparison.Ordinal));

        Assert.True(sent.ContainsKey("list"));
        Assert.Equal(1, read);
    }

    // A ruled tool's result_size_bytes for a plain result.
    private static long ToolResultSize(object? result)
    {
        var recorder = Captured.Configure(o => o.EventRules = new Dictionary<string, ToolEventRule> { ["t"] = "t_ran" });
        var interaction = RudderStackAI.StartInteraction(new() { UserId = "u" });
        interaction.RecordToolCall(new ToolCall { Id = "1", Name = "t", Error = false, Result = result });
        interaction.End();
        return (long)Assert.Single(recorder.Named("t_ran"))["result_size_bytes"]!;
    }

    [Fact]
    public void SerializerCapture_Fixture_Listed()
    {
        const string name = "serializer-capture-v0.1.json";
        var reasons = FixtureLoader.Load(name).Cases.Select(c => Applicability.Check(name, c, new OpRegistry())?.Reason).Distinct().ToList();

        var reason = Assert.Single(reasons);
        Assert.NotNull(reason);
        Assert.Skip(reason);
    }

    // --- value rules

    [Fact]
    public void ValueCapture_HostileGraphs_NeverThrow()
    {
        using var stream = new MemoryStream([1, 2]);
        var node = new Linked { Name = "root" };
        node.Next = node;
        object deep = "leaf";
        for (var i = 0; i < 70; i++) deep = new List<object?> { deep };
        var hostile = new Hostile { Stream = stream, Cycle = node, Deep = deep };

        var captured = ValueCapture.Capture(hostile, new CaptureBudget());
        var sent = ValueCapture.AppMap(new Dictionary<string, object?> { ["hostile"] = hostile });

        var o = Assert.IsType<JsonObject>(captured);
        Assert.Equal(["Keep", "Throws", "Converted", "Cycle", "Deep"], o.Select(p => p.Key));
        Assert.Equal("x", (string?)o["Keep"]);
        Assert.Null(o["Throws"]);
        Assert.Null(o["Converted"]);
        Assert.Equal("""{"Name":"root"}""", o["Cycle"]!.ToJsonString());
        var levels = 0;
        for (var n = o["Deep"]; n is JsonArray a; n = a.Count > 0 ? a[0] : null) levels++;
        Assert.Equal(ValueCapture.MaxDepth - 1, levels); // containers below the root up to depth 63
        var app = Assert.IsType<JsonObject>(sent["hostile"]);
        Assert.Equal("x", (string?)app["Keep"]);
        Assert.Equal("AQI=", (string?)app["Bytes"]); // app values keep bytes as JSON has them
        Assert.False(app.ContainsKey("Stream"));
    }

    [Fact]
    public void ValueCapture_ConvertsLeavesLikeJson()
    {
        var value = new Dictionary<string, object?>
        {
            ["utc"] = new DateTime(2026, 12, 3, 10, 4, 5, 678, DateTimeKind.Utc),
            ["offset"] = new DateTimeOffset(2026, 12, 3, 12, 4, 5, 678, TimeSpan.FromHours(2)),
            ["small_big"] = new BigInteger(42),
            ["huge_big"] = BigInteger.Parse("123456789012345678901234567890", CultureInfo.InvariantCulture),
            ["decimal"] = 0.25m,
            ["precise_decimal"] = 1.2345678901234567890123m,
            ["nan"] = double.NaN,
            ["float"] = 0.7f,
            ["float_95"] = 0.95f,
            ["half"] = (Half)0.1,
            ["float_inf"] = float.PositiveInfinity,
            ["day"] = DayOfWeek.Monday,
            ["id"] = Guid.Empty,
            ["named"] = new Named { Value = 1, Hidden = 2 },
            ["function"] = new Func<int>(() => 1),
            ["list"] = new List<object?> { 1, new Action(() => { }), typeof(int) },
            ["keys"] = new Dictionary<int, string> { [7] = "seven" },
        };

        var captured = ValueCapture.Capture(value, new CaptureBudget());

        Assert.Equal(
            """{"utc":"2026-12-03T10:04:05.678Z","offset":"2026-12-03T10:04:05.678Z","small_big":42,"huge_big":"123456789012345678901234567890","decimal":0.25,"precise_decimal":"1.2345678901234567890123","nan":null,"float":0.7,"float_95":0.95,"half":0.1,"float_inf":null,"day":1,"id":"00000000-0000-0000-0000-000000000000","named":{"named_value":1},"list":[1,null,null],"keys":{"7":"seven"}}""",
            captured!.ToJsonString());
    }

    [Fact]
    public void ValueCapture_StripsInlineBinary()
    {
        using var document = JsonDocument.Parse("""{ "b64_json": "AAAA", "media_type": "image/png" }""");
        var value = new List<object?>
        {
            "data:image/png;base64,iVBORw0KGgo=",
            "data:,plain",
            new byte[] { 1 },
            new ReadOnlyMemory<byte>([1]),
            new Memory<byte>([1]),
            new Dictionary<string, object?> { ["type"] = "image", ["data"] = "AAAA", ["bytes"] = "AA", ["alt"] = "cat" },
            new Dictionary<string, object?> { ["mimeType"] = "audio/wav", ["base64"] = "AAAA" },
            new Dictionary<string, object?> { ["type"] = "text", ["data"] = "kept" },
            JsonNode.Parse("""{ "type": "Buffer", "data": [1, 2, 255] }"""),
            document.RootElement,
        };

        var captured = ValueCapture.Capture(value, new CaptureBudget());

        Assert.Equal(
            """["data:image/png","data:",{"type":"image","alt":"cat"},{"mimeType":"audio/wav"},{"type":"text","data":"kept"},{"media_type":"image/png"}]""",
            captured!.ToJsonString());
        Assert.False(ValueCapture.TryCapture(new byte[] { 1 }, new CaptureBudget(), out _));
    }

    [Fact]
    public void ValueCapture_BudgetCutMedia_LosesPayload()
    {
        var media = new Dictionary<string, object?> { ["data"] = "AAAA", ["alt"] = "cat", ["type"] = "image" };

        // Root, then "data" and "alt": the budget ends before "type", the marker.
        var captured = ValueCapture.Capture(media, new CaptureBudget(3));

        Assert.Equal("""{"alt":"cat"}""", captured!.ToJsonString());
    }

    [Fact]
    public void ValueCapture_Converter_RunsOncePerReport()
    {
        var counted = new Counted();
        var getter = new CountedGetter();
        var report = new CaptureReport();

        var first = ValueCapture.Capture(new object?[] { counted, counted, getter, getter }, new CaptureBudget(), report);
        var second = ValueCapture.Capture(new Dictionary<string, object?> { ["again"] = counted, ["g"] = getter }, new CaptureBudget(), report);

        Assert.Equal("""["counted","counted",{"Value":"v"},{"Value":"v"}]""", first!.ToJsonString());
        Assert.Equal("""{"again":"counted","g":{"Value":"v"}}""", second!.ToJsonString());
        Assert.Equal(1, CountingConverter.Writes);
        Assert.Equal(1, getter.Reads);

        ValueCapture.Capture(counted, new CaptureBudget());
        ValueCapture.Capture(getter, new CaptureBudget());

        Assert.Equal(2, CountingConverter.Writes);
        Assert.Equal(2, getter.Reads);
    }

    [Fact]
    public void ValueCapture_AppMapsOfOneReport_RunSerializersOnce()
    {
        var counted = new Counted();
        var getter = new CountedGetter();
        var report = new CaptureReport();

        // One report's context and custom properties holding the same values, then its content.
        var context = ValueCapture.AppMap(new Dictionary<string, object?> { ["c"] = counted, ["g"] = getter }, report: report);
        var properties = ValueCapture.AppMap(new Dictionary<string, object?> { ["c2"] = counted, ["g2"] = getter }, report: report);
        var content = ValueCapture.Capture(new object?[] { counted, getter }, new CaptureBudget(), report);

        Assert.Equal("""{"c":"counted","g":{"Value":"v"}}""", context.ToJsonString());
        Assert.Equal("""{"c2":"counted","g2":{"Value":"v"}}""", properties.ToJsonString());
        Assert.Equal("""["counted",{"Value":"v"}]""", content!.ToJsonString());
        Assert.Equal(1, CountingConverter.Writes);
        Assert.Equal(1, getter.Reads);
    }

    [Fact]
    public void ValueCapture_ConverterThrows_NullOrOmittedWhereNullForbidden()
    {
        var calls = new object[] { new Dictionary<string, object?> { ["name"] = "lookup", ["arguments"] = new Failing() } };

        var captured = ValueCapture.Capture(new Dictionary<string, object?> { ["a"] = new Failing(), ["b"] = 1 }, new CaptureBudget());
        var kept = ValueCapture.TryCapture(new Failing(), new CaptureBudget(), out var root);
        var content = CallContent.Capture(new Failing(), "answer", calls);

        Assert.Equal("""{"a":null,"b":1}""", captured!.ToJsonString());
        Assert.True(kept);
        Assert.Null(root);
        Assert.NotNull(content);
        Assert.Null(content.InputMessages); // input_messages is an array: a failed one is left out, not null
        Assert.Equal("answer", content.OutputText);
        Assert.Equal("""[{"name":"lookup","arguments":null}]""", content.OutputToolCalls!.ToJsonString());
        Assert.Null(CallContent.Capture(new Failing(), null, new Failing()));
    }

    [Fact]
    public void ValueCapture_ContentCaptureOff_RunsNoAppSerializer()
    {
        var warnings = new List<string>();
        Warnings.Sink = warnings.Add;
        var extra = new Dictionary<string, object?> { ["output_text"] = new Counted(), ["responseText"] = new Counted(), ["plan"] = "pro" };
        var off = CapturePolicyResolver.Resolve(CaptureContentPolicy.None);
        var on = CapturePolicyResolver.Resolve(CaptureContentPolicy.All);

        var withheld = ValueCapture.AppMap(extra, key => !ContentProperties.DropContentProperty(key, off));

        Assert.Equal("""{"plan":"pro"}""", withheld.ToJsonString());
        Assert.Equal(0, CountingConverter.Writes);
        Assert.Equal(2, warnings.Count);

        var sent = ValueCapture.AppMap(extra, key => !ContentProperties.DropContentProperty(key, on));

        Assert.Equal("""{"output_text":"counted","responseText":"counted","plan":"pro"}""", sent.ToJsonString());
        Assert.Equal(2, CountingConverter.Writes);
    }

    // --- call content

    [Fact]
    public void CallContent_OverCaptureBudget_DropsNewestMessages()
    {
        var messages = Enumerable.Range(0, 10).Select(i => new Dictionary<string, object?>
        {
            ["role"] = "user",
            ["parts"] = new List<object?>
            {
                new Dictionary<string, object?> { ["type"] = "text", ["content"] = $"m{i}" },
                new Dictionary<string, object?> { ["type"] = "rows", ["values"] = Enumerable.Repeat<object?>("v", 15_000).ToList() },
            },
        }).ToList();

        var content = CallContent.Capture(messages, null, null);

        var kept = content!.InputMessages!.Select(m => (string?)m!["parts"]![0]!["content"]).ToList();
        Assert.InRange(kept.Count, 1, 9);
        Assert.Equal(Enumerable.Range(0, kept.Count).Select(i => $"m{i}"), kept); // oldest kept, newest gone
        Assert.False(content.InputTruncated);
    }

    [Fact]
    public void CallContent_ShapesMessagesAndCapsStrings()
    {
        var longText = new string('a', CallContent.MaxCodePoints) + "😀tail";
        var messages = new List<object?>
        {
            new Dictionary<string, object?> { ["role"] = "system", ["parts"] = new List<object?> { new Dictionary<string, object?> { ["type"] = "text", ["content"] = longText } } },
            new Dictionary<string, object?> { ["role"] = "user", ["name"] = "u1", ["parts"] = new List<object?>
            {
                new Dictionary<string, object?> { ["type"] = "uri", ["uri"] = "data:image/png;base64,AAAA" },
                new Dictionary<string, object?> { ["type"] = "blob", ["mime_type"] = "image/png", ["content"] = "AAAA" },
                new Dictionary<string, object?> { ["no_type"] = true },
            } },
            new Dictionary<string, object?> { ["parts"] = new List<object?>() },
            "not a message",
        };
        var calls = new List<object?>
        {
            new Dictionary<string, object?> { ["name"] = "lookup", ["id"] = "call_1", ["arguments"] = """{"order":"A-1"}""" },
            new Dictionary<string, object?> { ["name"] = "raw", ["id"] = 7, ["arguments"] = "not json" },
            new Dictionary<string, object?> { ["name"] = "none" },
            new Dictionary<string, object?> { ["name"] = "" },
        };

        var content = CallContent.Capture(messages, longText + longText, calls)!;

        Assert.True(content.InputTruncated);
        Assert.Equal(CallContent.MaxCodePoints, content.InputMessages![0]!["parts"]![0]!["content"]!.GetValue<string>().Length);
        Assert.Equal(
            """{"role":"user","name":"u1","parts":[{"type":"blob","mime_type":"image/png"},{"type":"blob","mime_type":"image/png"}]}""",
            content.InputMessages[1]!.ToJsonString());
        Assert.Equal(2, content.InputMessages.Count);
        Assert.Equal(CallContent.MaxCodePoints, content.OutputText!.Length);
        Assert.Equal(
            """[{"id":"call_1","name":"lookup","arguments":{"order":"A-1"}},{"name":"raw","arguments":"not json"},{"name":"none"}]""",
            content.OutputToolCalls!.ToJsonString());
    }

    [Fact]
    public void CallContent_ToolArguments_KeepNodeDepthAndParseLikeJson()
    {
        // Far past JsonDocument's default 64 levels: the text still parses, then keeps what arguments keep.
        const int nested = 10_000;
        object graph = new List<object?>();
        for (var i = 1; i < 100; i++) graph = new List<object?> { graph };
        var calls = new List<object?>
        {
            new Dictionary<string, object?> { ["name"] = "text", ["arguments"] = new string('[', nested) + new string(']', nested) },
            new Dictionary<string, object?> { ["name"] = "graph", ["arguments"] = graph },
            new Dictionary<string, object?> { ["name"] = "null", ["arguments"] = "null" },
            new Dictionary<string, object?> { ["name"] = "scalar", ["arguments"] = " 42 " },
            new Dictionary<string, object?> { ["name"] = "repeated", ["arguments"] = """{"a":1,"b":2,"a":3}""" },
            new Dictionary<string, object?> { ["name"] = "trailing", ["arguments"] = "{} x" },
        };

        var content = CallContent.Capture(null, null, calls)!.OutputToolCalls!;

        // Node.js seeds the walk with the field and the call: 2 of the 64 levels are spent above the arguments.
        Assert.Equal(ValueCapture.MaxDepth - 2, Levels(content[0]!["arguments"]));
        Assert.Equal(ValueCapture.MaxDepth - 2, Levels(content[1]!["arguments"]));
        Assert.Equal("""{"name":"null","arguments":null}""", content[2]!.ToJsonString());
        Assert.Equal("""{"name":"scalar","arguments":42}""", content[3]!.ToJsonString());
        Assert.Equal("""{"name":"repeated","arguments":{"a":3,"b":2}}""", content[4]!.ToJsonString());
        Assert.Equal("""{"name":"trailing","arguments":"{} x"}""", content[5]!.ToJsonString());
    }

    private static int Levels(JsonNode? node)
    {
        var levels = 0;
        for (; node is JsonArray a; node = a.Count > 0 ? a[0] : null) levels++;
        return levels;
    }

    // --- fixture builders

    // capture-budget descriptors: $repeat shares one built value, $nest wraps it level by level.
    private static object? BuildShared(JsonElement d)
    {
        switch (d.ValueKind)
        {
            case JsonValueKind.Array:
                return d.EnumerateArray().Select(BuildShared).ToList();
            case JsonValueKind.Object when d.TryGetProperty("$repeat", out var repeat):
                var one = BuildShared(repeat);
                return Enumerable.Repeat(one, d.GetProperty("times").GetInt32()).ToList();
            case JsonValueKind.Object when d.TryGetProperty("$nest", out var nest):
                return Nest(BuildShared(nest), d);
            case JsonValueKind.Object:
                return d.EnumerateObject().ToDictionary(p => p.Name, p => BuildShared(p.Value));
            default:
                return Scalar(d);
        }
    }

    // app-value-cycles descriptors: also $up (the container k levels above) and $same (one value at several places).
    private static object? BuildApp(JsonElement d, List<object> ancestors, Dictionary<string, object?> named)
    {
        switch (d.ValueKind)
        {
            case JsonValueKind.Array:
                var list = new List<object?>();
                ancestors.Add(list);
                foreach (var e in d.EnumerateArray()) list.Add(BuildApp(e, ancestors, named));
                ancestors.RemoveAt(ancestors.Count - 1);
                return list;
            case JsonValueKind.Object when d.TryGetProperty("$up", out var up):
                return ancestors[^up.GetInt32()];
            case JsonValueKind.Object when d.TryGetProperty("$same", out var same):
                if (!d.TryGetProperty("value", out var value)) return named[same.GetString()!];
                return named[same.GetString()!] = BuildApp(value, ancestors, named);
            case JsonValueKind.Object when d.TryGetProperty("$nest", out var nest):
                return Nest(BuildApp(nest, ancestors, named), d);
            case JsonValueKind.Object:
                var map = new Dictionary<string, object?>();
                ancestors.Add(map);
                foreach (var p in d.EnumerateObject()) map[p.Name] = BuildApp(p.Value, ancestors, named);
                ancestors.RemoveAt(ancestors.Count - 1);
                return map;
            default:
                return Scalar(d);
        }
    }

    private static object? Nest(object? level, JsonElement d)
    {
        var depth = d.GetProperty("depth").GetInt32();
        for (var i = 0; i < depth; i++)
        {
            var below = level;
            level = d.TryGetProperty("keys", out var keys)
                ? keys.EnumerateArray().ToDictionary(k => k.GetString()!, _ => below)
                : Enumerable.Repeat(below, d.GetProperty("width").GetInt32()).ToList();
        }
        return level;
    }

    private static object? Scalar(JsonElement d) => d.ValueKind switch
    {
        JsonValueKind.String => d.GetString(),
        JsonValueKind.Number => d.TryGetInt64(out var l) ? l : d.GetDouble(),
        JsonValueKind.True => true,
        JsonValueKind.False => false,
        _ => null,
    };

    private static int Count(JsonNode? node) => node switch
    {
        JsonObject o => 1 + o.Sum(p => Count(p.Value)),
        JsonArray a => 1 + a.Sum(Count),
        _ => 1,
    };

    // Compact JSON with object keys sorted, as the fixture hashes it.
    private static string Canonical(JsonNode? node) => node switch
    {
        JsonObject o => "{" + string.Join(",", o.OrderBy(p => p.Key, StringComparer.Ordinal).Select(p => JsonSerializer.Serialize(p.Key) + ":" + Canonical(p.Value))) + "}",
        JsonArray a => "[" + string.Join(",", a.Select(Canonical)) + "]",
        null => "null",
        _ => node.ToJsonString(),
    };

    // --- app types

    private sealed class Linked
    {
        public string? Name { get; set; }
        public Linked? Next { get; set; }
    }

    private sealed class Hostile
    {
        public string Keep { get; set; } = "x";
        public byte[] Bytes { get; set; } = [1, 2];
        public Stream? Stream { get; set; }
        public ReadOnlyMemory<byte> Memory { get; set; } = new byte[] { 3 };
        public string Throws => throw new InvalidOperationException(Keep);
        public Failing Converted { get; set; } = new();
        public object? Cycle { get; set; }
        public object? Deep { get; set; }
    }

    private sealed class Named
    {
        [JsonPropertyName("named_value")]
        public int Value { get; set; }

        [JsonIgnore]
        public int Hidden { get; set; }
    }

    private sealed class CountedGetter
    {
        public int Reads;

        public string Value
        {
            get
            {
                Reads++;
                return "v";
            }
        }
    }

    [JsonConverter(typeof(CountingConverter))]
    private sealed class Counted;

    private sealed class CountingConverter : JsonConverter<Counted>
    {
        public static int Writes;

        public override Counted Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) => throw new NotSupportedException();

        public override void Write(Utf8JsonWriter writer, Counted value, JsonSerializerOptions options)
        {
            Writes++;
            writer.WriteStringValue("counted");
        }
    }

    [JsonConverter(typeof(FailingConverter))]
    private sealed class Failing;

    private sealed class FailingConverter : JsonConverter<Failing>
    {
        public override Failing Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) => throw new NotSupportedException();

        public override void Write(Utf8JsonWriter writer, Failing value, JsonSerializerOptions options) =>
            throw new InvalidOperationException("converter");
    }
}
