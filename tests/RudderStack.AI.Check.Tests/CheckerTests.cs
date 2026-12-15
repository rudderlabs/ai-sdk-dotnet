using System.Numerics;
using System.Text.Json;
using System.Text.Json.Nodes;
using Json.Schema;
using RudderStack.AI.Testing;
using Xunit;

namespace RudderStack.AI.Check.Tests;

public sealed class CheckerTests : IDisposable
{
    private static readonly string[] PatternErrors = ["FAIL: #0 ai_user_action (client schema): properties.xa: not of type integer", "FAIL: #0 ai_user_action (client schema): properties: unexpected 'yb'"];
    private static readonly string[] FeatureValues = ["x=y", "z"];
    private readonly string _temp = Directory.CreateTempSubdirectory("ai-check-tests-").FullName;
    private static string Data(string file) => Path.Combine(AppContext.BaseDirectory, "TestData", file);
    private static string Fixture(string file) => Path.Combine(AppContext.BaseDirectory, "spec", "fixtures", "migration-check", file + ".jsonl");
    private string Write(string file, string content)
    {
        var path = Path.Combine(_temp, file);
        File.WriteAllText(path, content);
        return path;
    }
    private static (int Code, string Out, string Err) Run(params string[] args)
    {
        using var stdout = new StringWriter();
        using var stderr = new StringWriter();
        var code = Program.Run(args, stdout, stderr);
        return (code, stdout.ToString(), stderr.ToString());
    }
    public static IEnumerable<TheoryDataRow<string, string>> MigrationCases()
    {
        using var doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "spec", "fixtures", "migration-check-v0.1.json")));
        foreach (var c in doc.RootElement.GetProperty("cases").EnumerateArray()) yield return new(c.GetProperty("name").GetString()!, c.GetRawText());
    }
    [Theory]
    [MemberData(nameof(MigrationCases))]
    public void EveryMigrationCase(string name, string json)
    {
        Assert.NotEmpty(name);
        using var doc = JsonDocument.Parse(json);
        var c = doc.RootElement;
        var args = new List<string> { c.GetProperty("command").GetString()! };
        args.AddRange(c.GetProperty("captures").EnumerateArray().Select(x => Fixture(x.GetString()!)));
        args.AddRange(c.GetProperty("args").EnumerateArray().Select(x => x.GetString()!));
        var (Code, Out, Err) = Run([.. args]);
        Assert.Equal(c.GetProperty("exit_code").GetInt32(), Code);
        if (c.GetProperty("stdout").ValueKind != JsonValueKind.Null) Assert.Equal(c.GetProperty("stdout").GetString(), Out);
    }
    [Fact]
    public void ValuesMatchPython()
    {
        var inputs = File.ReadAllText(Data("values.txt")).Split('\n');
        var expected = File.ReadAllText(Data("values.expected")).TrimEnd('\n').Split('\n');
        Assert.Equal(inputs.Length, expected.Length);
        for (var i = 0; i < inputs.Length; i++)
        {
            if (expected[i] == "error") { Assert.Throws<FormatException>(() => Json.Parse(inputs[i])); continue; }
            var value = Json.Parse(inputs[i]);
            var want = JsonSerializer.Deserialize<string[]>(expected[i]);
            Assert.Equal(want, new[] { Python.Repr(value), Python.Dumps(value), Python.Dumps(value, 2) });
        }
    }
    [Fact]
    public void IntegerLimitAndTruthiness()
    {
        Assert.IsType<BigInteger>(Json.Parse(new string('1', 4300)));
        Assert.Throws<FormatException>(() => Json.Parse("-" + new string('1', 4301)));
        foreach (var v in new object?[] { null, false, BigInteger.Zero, 0.0, "", new List<object?>(), new Dictionary<string, object?>() }) Assert.False(Json.Truthy(v));
        foreach (var v in new object?[] { true, BigInteger.MinusOne, 0.5, "0", new List<object?> { null }, new Dictionary<string, object?> { ["k"] = null } }) Assert.True(Json.Truthy(v));
        Assert.Equal("('x',)", Python.Tuple(["x"]));
        Assert.Equal("bool", Python.TypeName(true));
        Assert.Equal("float", Python.TypeName(1.0));
        Assert.Equal("7", Json.Text(new BigInteger(7)));
    }
    [Theory]
    [InlineData("{}")]
    [InlineData("[]")]
    [InlineData("{")]
    [InlineData("{\"$id\":\"https://example.com/s\"}")]
    [InlineData("{\"$id\":\"https://example.com/s\",\"$defs\":{},\"type\":5}")]
    [InlineData("{\"$id\":\"https://example.com/s\",\"$defs\":{},\"maxLength\":-1}")]
    [InlineData("{\"$id\":\"https://example.com/s\",\"$defs\":{},\"minItems\":-1}")]
    [InlineData("{\"$id\":\"https://example.com/s\",\"$defs\":{},\"maxItems\":1.5}")]
    [InlineData("{\"$id\":\"https://example.com/s\",\"$defs\":{},\"unknown\":true}")]
    [InlineData("{\"$id\":\"https://example.com/s\",\"$defs\":{},\"pattern\":\"[\"}")]
    [InlineData("{\"$id\":\"https://example.com/s\",\"$defs\":{},\"allOf\":[]}")]
    [InlineData("{\"$id\":\"https://example.com/s\",\"$defs\":{},\"properties\":[]}")]
    [InlineData("{\"$id\":\"https://example.com/s\",\"$defs\":{},\"items\":5}")]
    [InlineData("{\"$id\":\"https://example.com/s\",\"$defs\":{\"x\":{\"$id\":\"https://example.com/x\"}}}")]
    [InlineData("{\"$id\":\"relative\",\"$defs\":{}}")]
    [InlineData("{\"$schema\":\"http://json-schema.org/draft-07/schema#\",\"$id\":\"https://example.com/s\",\"$defs\":{}}")]
    [InlineData("{\"$schema\":null,\"$id\":\"https://example.com/s\",\"$defs\":{}}")]
    public void InvalidSchemaIsUsageFailure(string content)
    {
        var schema = Write("schema.json", content);
        foreach (var flag in new[] { "--spec", "--client-schema" })
        {
            var (Code, Out, Err) = Run("check", Fixture("empty"), "--no-ai-events", flag, schema);
            Assert.Equal(2, Code);
            Assert.Empty(Out);
            Assert.Equal($"error: {schema}: cannot read schema\n", Err);
        }
    }
    [Theory]
    [InlineData("{}")]
    [InlineData("{\"ai_user_action\":{\"$ref\":\"#/$defs/missing\"}}")]
    [InlineData("{\"ai_user_action\":{\"$ref\":\"https://example.com/missing#/x\"}}")]
    [InlineData("{\"ai_user_action\":{\"$ref\":\"#anchor\"}}")]
    public void UnresolvableSchemaIsUsageFailure(string defs)
    {
        var schema = Write("schema.json", "{\"$id\":\"https://example.com/s\",\"$defs\":" + defs + "}");
        var (Code, Out, Err) = Run("check", Fixture("pass"), defs == "{}" ? "--spec" : "--client-schema", schema);
        Assert.Equal(2, Code);
        Assert.Empty(Out);
        Assert.Equal($"error: {schema}: cannot read schema\n", Err);
    }
    [Fact]
    public void AdditionalPropertiesSkipPatterns()
    {
        var schema = Write("schema.json", """{"$id":"https://example.com/p","$defs":{"ai_user_action":{"properties":{"source":{},"a":{}},"patternProperties":{"^x":{"type":"integer"}},"additionalProperties":false}}}""");
        var capture = Write("capture.jsonl", """{"event":"ai_user_action","properties":{"source":"client","xa":"s","yb":1}}""");
        var (Code, Out, Err) = Run("check", capture, "--client-schema", schema);
        Assert.Equal(PatternErrors, Out.Split('\n').Where(l => l.Contains("(client schema)", StringComparison.Ordinal)));
    }
    [Fact]
    public void NodeSchemaKeywordMessages()
    {
        var spec = Write("keywords.json", """
            {"$id":"https://example.com/s","$defs":{"e":{
              "type":"object","required":["a","z"],"additionalProperties":false,
              "properties":{
                "a":{"type":["string","null"]},"b":{"const":1.0},
                "c":{"oneOf":[{"type":"integer"},{"type":"number"}]},
                "d":{"maxLength":1},"f":{"maximum":1},"g":{"items":false},"h":false,
                "i":{"if":{"type":"string"},"then":{"pattern":"^x"},"else":{"minimum":0}},
                "j":{"$ref":"https://example.com/client#/$defs/c"},"k":{"uniqueItems":true},
                "l":{"anyOf":[{"type":"string"}]},"m":{"not":{"type":"string"}},
                "n":{"enum":[1,true]},"o":{"minLength":2},"p":{"minItems":1},"r":{"maxItems":2}
            }}}}
            """);
        var client = Write("client.json", """{"$id":"https://example.com/client","$defs":{"c":{"$ref":"#/$defs/d"},"d":{"type":"integer"}}}""");
        var schemas = new Schemas(spec, client);
        var instance = Json.Parse("""{"a":1,"b":true,"c":1,"d":"😀😀","f":2,"g":[1],"h":1,"i":"y","j":1.5,"k":[{"x":1},{"x":1.0}],"l":1,"m":"s","n":1.0,"o":"😀","p":[],"q":1,"r":[1,2,3]}""");
        Assert.Equal(
        [
            "properties.a: not of type string or null", "properties.b: not 1.0",
            "properties.c: does not match exactly one of oneOf", "properties.d: longer than 1",
            "properties.f: greater than 1", "properties.g: fails items", "properties.i: does not match '^x'",
            "properties.j: not of type integer", "properties.k: items not unique",
            "properties.l: matches none of anyOf", "properties.m: matches a schema it must not",
            "properties.o: shorter than 2", "properties.p: fails minItems", "properties.r: fails maxItems",
            "properties: missing required 'z'", "properties: not allowed",
            "properties: unexpected 'q'"
        ], schemas.Errors(schemas.Spec, "e", instance));
        Assert.Equal(["properties.i: less than 0", "properties: unexpected 'z'"],
            schemas.Errors(schemas.Spec, "e", Json.Parse("""{"a":"","z":1,"i":-1,"n":true,"c":1.5,"p":[1],"r":[1,2]}""")));
    }
    [Theory]
    [InlineData("format")]
    [InlineData("propertyNames")]
    [InlineData("unevaluatedProperties")]
    public void UnsupportedKeywordsMatchNode(string keyword)
    {
        var spec = Write("schema.json", "{\"$id\":\"https://example.com/s\",\"$defs\":{},\"" + keyword + "\":1}");
        Assert.Equal(2, Run("check", Fixture("empty"), "--no-ai-events", "--spec", spec).Code);
    }
    [Theory]
    [InlineData(0, "minItems")]
    [InlineData(1, null)]
    [InlineData(101, "maxItems")]
    public void BundledElicitationRequestedFieldsBounds(int count, string? failedKeyword)
    {
        var lines = File.ReadAllLines(Fixture("mcp_requested_fields"));
        var elicitation = JsonNode.Parse(lines[1])!;
        elicitation["properties"]!["requested_fields"] = JsonSerializer.SerializeToNode(Enumerable.Range(0, count).Select(index => $"f{index}"));
        lines[1] = elicitation.ToJsonString();

        var (Code, Out, Err) = Run("check", Write("capture.jsonl", string.Join('\n', lines)), "--capture-content");
        Assert.Empty(Err);
        Assert.Equal(failedKeyword == null ? 0 : 1, Code);
        var failures = Out.Split('\n').Where(line => line.StartsWith("FAIL:", StringComparison.Ordinal));
        Assert.Equal(failedKeyword == null ? [] : [$"FAIL: #1 mcp_elicitation_completed (spec): properties.requested_fields: fails {failedKeyword}"], failures);
    }
    [Fact]
    public void BundledSchemasAndAnnotations()
    {
        var schemas = new Schemas();
        Assert.Equal("https://rudderstack.com/schemas/ai-events/0.4.0", Json.Get(schemas.Spec, "$id"));
        Assert.Equal("https://rudderstack.com/schemas/ai-client-events/0.2.0", Json.Get(schemas.Client, "$id"));
        var specDirectory = Path.Combine(AppContext.BaseDirectory, "spec");
        var assembly = typeof(Schemas).Assembly;
        var files = Directory.GetFiles(specDirectory, "*.schema.json");
        Assert.Equal(files.Select(file => "spec." + Path.GetFileName(file)).Order(StringComparer.Ordinal),
            assembly.GetManifestResourceNames().Where(name => name.EndsWith(".schema.json", StringComparison.Ordinal)).Order(StringComparer.Ordinal));
        foreach (var file in files)
        {
            using var stream = assembly.GetManifestResourceStream("spec." + Path.GetFileName(file));
            Assert.NotNull(stream);
            using var memory = new MemoryStream();
            stream.CopyTo(memory);
            Assert.Equal(File.ReadAllBytes(file), memory.ToArray());
        }
        var spec = Write("annotations.json", """{"$id":"https://example.com/s","$defs":{"e":{"title":"t","description":"d","examples":[1],"default":1,"$comment":"c","deprecated":true}}}""");
        schemas = new Schemas(spec);
        Assert.Empty(schemas.Errors(schemas.Spec, "e", Json.Parse("{}")));
        Assert.Equal("[NaN, Infinity, -Infinity]", Python.Dumps(Json.Parse("[NaN, Infinity, -Infinity]", true)));
    }
    [Theory]
    [InlineData(512, "[", "]")]
    [InlineData(1500, "[", "]")]
    [InlineData(9998, "[", "]")]
    [InlineData(9998, "{\"a\":", "}")]
    public void DeepCapturesWorkInBothCommands(int depth, string open, string close)
    {
        var value = string.Concat(Enumerable.Repeat(open, depth)) + "0" + string.Concat(Enumerable.Repeat(close, depth));
        var capture = Write("deep.jsonl", "{\"event\":\"x\",\"properties\":{\"payload\":" + value + "}}\n");
        var (Code, Out, Err) = Run("check", capture, "--no-ai-events");
        Assert.Equal(0, Code);
        Assert.Empty(Err);
        Assert.Contains("RESULT: PASS", Out);
        Assert.Equal((0, "| Event | Status | Before | After |\n|---|---|---|---|\n| `x` | unchanged | 1 | 1 |\n", ""),
            Run("what-changes", capture, capture));
    }
    [Fact]
    public void DeepChangedCaptureFormatsWithoutCrashing()
    {
        var value = new string('[', 9998) + "0" + new string(']', 9998);
        var before = Write("before.jsonl", "{\"event\":\"x\",\"properties\":{\"payload\":" + value + ",\"marker\":0}}\n");
        var after = Write("after.jsonl", "{\"event\":\"x\",\"properties\":{\"payload\":" + value + ",\"marker\":1}}\n");
        using var stderr = new StringWriter();
        Assert.Equal(0, Program.Run(["what-changes", before, after], TextWriter.Null, stderr));
        Assert.Empty(stderr.ToString());
    }
    [Fact]
    public void DeepInvalidWrapperNameFormatsWithoutCrashing()
    {
        var value = new string('[', 9997) + "0" + new string(']', 9997);
        var capture = Write("deep-name.jsonl", "{\"event\":\"ai_task_started\",\"anonymousId\":\"ai_system\",\"context\":{\"wrapperLibrary\":{\"name\":" + value + "}},\"properties\":{}}\n");
        var (Code, Out, Err) = Run("check", capture);
        Assert.Equal(1, Code);
        Assert.Empty(Err);
        Assert.Contains("context.wrapperLibrary.name is " + value, Out);
    }
    [Fact]
    public void DeepSchemaConstantComparisonDoesNotCrash()
    {
        var value = new string('[', 9995) + "0" + new string(']', 9995);
        var schema = Write("deep-const.schema.json", "{\"$id\":\"https://example.com/deep\",\"$defs\":{\"ai_task_started\":{\"properties\":{\"payload\":{\"const\":" + value + "}}}}}");
        var capture = Write("deep-const.jsonl", "{\"event\":\"ai_task_started\",\"anonymousId\":\"ai_system\",\"context\":{\"wrapperLibrary\":{\"name\":\"ai-sdk-dotnet\",\"specVersion\":\"0.4.0\"}},\"properties\":{\"payload\":" + value + "}}\n");
        var (Code, _, Err) = Run("check", capture, "--spec", schema);
        Assert.Equal(0, Code);
        Assert.Empty(Err);
    }
    [Theory]
    [InlineData(10000, 0)]
    [InlineData(10001, 2)]
    [InlineData(30000, 2)]
    public void CapturePolicyUsesTheSameDepthLimit(int depth, int code)
    {
        var policy = new string('[', depth) + "0" + new string(']', depth);
        var (Code, _, Err) = Run("check", Fixture("empty"), "--no-ai-events", "--capture-policy", policy);
        Assert.Equal(code, Code);
        if (code == 0) Assert.Contains("captureContent object read as true", Err);
        else Assert.StartsWith("error: argument --capture-policy: invalid JSON\n", Err);
    }
    [Theory]
    [InlineData("userId")]
    [InlineData("some_id")]
    [InlineData("some_ID")]
    [InlineData("someID")]
    [InlineData("on_behalf_of")]
    [InlineData("interaction_id")]
    [InlineData("sessionId")]
    [InlineData("start_time")]
    [InlineData("createdAt")]
    [InlineData("created_at")]
    [InlineData("TimeUnixNano")]
    [InlineData("elapsed_ms")]
    public void FinalNewlineKeysRemainVisible(string key)
    {
        string Capture(string name, string value) => Write(name, JsonSerializer.Serialize(new
        {
            @event = "x",
            properties = new Dictionary<string, string> { [key + "\n"] = value }
        }) + "\n");
        var (Code, Out, Err) = Run("what-changes", Capture("before.jsonl", "before"), Capture("after.jsonl", "after"));
        Assert.Equal(0, Code);
        Assert.Empty(Err);
        Assert.Contains("| `x` | changed | 1 | 1 |", Out);
        Assert.Contains("\"" + key + "\\n\": \"before\"", Out);
        Assert.Contains("\"after\"", Out);
    }
    [Fact]
    public void SdkSpanValidatesAgainstBundledSpanSchema()
    {
        using var recorder = new Recorder();
        RudderStackAI.Configure(o => { o.Analytics = recorder; o.EmitSpans = true; });
        try
        {
            using var span = RudderStackAI.StartSpan(new SpanOptions { Name = "lookup", Operation = SpanOperation.Retrieval });
            span.End();
            var wire = Assert.Single(recorder.Tracks);
            // RudderAnalytics mints this field; Recorder keeps only the SDK's track arguments.
            wire["messageId"] = span.TraceId + "-" + span.SpanId;
            using var stream = typeof(Schemas).Assembly.GetManifestResourceStream("spec.ai-otel-span-v0.1.schema.json")!;
            var schema = JsonNode.Parse(stream)!.AsObject();
            // The checker supports fewer override keywords than the full span schema.
            // Validate its wrapper context with the checker too, using the bundled definition.
            var document = new JsonObject
            {
                ["$id"] = schema["$id"]!.DeepClone(),
                ["$defs"] = new JsonObject
                {
                    ["span"] = new JsonObject
                    {
                        ["properties"] = new JsonObject { ["context"] = schema["properties"]!["context"]!.DeepClone() }
                    }
                }
            };
            var schemas = new Schemas(Write("span.schema.json", document.ToJsonString()));
            Assert.Empty(schemas.Errors(schemas.Spec, "span", Json.Parse(wire.ToJsonString())));
            using var instance = JsonDocument.Parse(wire.ToJsonString());
            Assert.True(JsonSchema.FromText(schema.ToJsonString()).Evaluate(instance.RootElement).IsValid);
        }
        finally
        {
            RudderStackAI.Configure(o => { o.Analytics = null; o.EmitSpans = false; });
        }
    }
    [Theory]
    [InlineData(10001, "[", "]")]
    [InlineData(30000, "[", "]")]
    [InlineData(30000, "{\"a\":", "}")]
    public void ExcessiveCaptureNestingMatchesNode(int depth, string open, string close)
    {
        var capture = Write("deep.jsonl", string.Concat(Enumerable.Repeat(open, depth)) + "0" + string.Concat(Enumerable.Repeat(close, depth)) + "\n");
        Assert.Equal((2, "", $"error: {capture}:1: not valid JSON\n"), Run("check", capture));
        Assert.Equal((2, "", $"error: {capture}:1: not valid JSON\n"), Run("what-changes", capture, capture));
    }
    [Fact]
    public void ArraySpansAndLargeScalarPoliciesMatchNode()
    {
        var expected = File.ReadAllText(Data("node-pass.expected"));
        Assert.Equal((0, expected, ""), Run("check", Fixture("pass"), "--capture-policy", """{"spans":[]}"""));
        Assert.Equal((0, expected, "[rudderstack-ai] captureContent number read as true; pass a boolean or an object\n"),
            Run("check", Fixture("pass"), "--capture-policy", new string('1', 4301)));
    }
    [Theory]
    [InlineData("bad%ZZ")]
    [InlineData("bad%FF")]
    public void InvalidReferenceFragmentMatchesNode(string name)
    {
        var schema = Write("schema.json", "{\"$id\":\"https://example.com/s\",\"$defs\":{\"ai_user_action\":{\"$ref\":\"#/$defs/" + name + "\"},\"" + name + "\":{}}}");
        Assert.Equal((2, "", $"error: {schema}: cannot read schema\n"), Run("check", Fixture("pass"), "--client-schema", schema));
    }
    [Fact]
    public void AstralNegativeDigitMatchesNode() =>
        Assert.Equal((1, File.ReadAllText(Data("node-astral-digit.expected")), ""),
            Run("check", Fixture("pass"), "--feature", "-𝟙"));
    [Fact]
    public void CaptureReadFailures()
    {
        var badUtf8 = Path.Combine(_temp, "utf8.jsonl");
        File.WriteAllBytes(badUtf8, [0xff]);
        foreach (var path in new[] { "", badUtf8, _temp, Path.Combine(_temp, "missing") })
        {
            var (Code, _, Err) = Run("check", path);
            Assert.Equal(2, Code);
            Assert.Equal($"error: {path}: cannot read file\n", Err);
        }
        var bom = Write("bom.jsonl", "\ufeff{}");
        Assert.Contains("not valid JSON", Run("check", bom).Err);
        Assert.Contains("cannot read schema", Run("check", Fixture("pass"), "--spec", Path.Combine(_temp, "missing")).Err);
    }
    [Theory]
    [InlineData("--", "a", true)]
    [InlineData("a", "--", true)]
    [InlineData("--", "--", true)]
    [InlineData("a", "-x", false)]
    [InlineData("--x=1", "a", false)]
    public void PositionalParsing(string a, string b, bool valid)
    {
        if (valid) Assert.Single(Arguments.Parse([a, b], true).Positionals);
        else Assert.Throws<UsageError>(() => Arguments.Parse([a, b], true));
    }
    [Fact]
    public void NegativeArgumentsAllowOnlyOneFinalNewline()
    {
        Assert.Equal("-1\n", Assert.Single(Arguments.Parse(["a", "--feature", "-1\n"], true).List("feature")));
        Assert.Throws<UsageError>(() => Arguments.Parse(["a", "--feature", "-1\n\n"], true));
    }
    [Fact]
    public void ArgparseEdgeCases()
    {
        var p = Arguments.Parse(["--feature=x=y", "-", "--feature", "z"], true);
        Assert.Equal(FeatureValues, p.List("feature"));
        Assert.Equal("-", Assert.Single(p.Positionals));
        Assert.Equal("-١", Assert.Single(Arguments.Parse(["--feature", "-١", "a"], true).List("feature")));
        Assert.Equal("--weird value", Assert.Single(Arguments.Parse(["--weird value", "--feature", ""], true).Positionals));
        Assert.Throws<UsageError>(() => Arguments.Parse(["a", "--feature", "-x"], true));
        Assert.Throws<UsageError>(() => Arguments.Parse(["a", "--expect-joins", "--"], true));
        Assert.Equal(2, Run("bad-command").Code);
        Assert.Equal(2, Run().Code);
        Assert.Equal(2, Run("check", Fixture("pass"), "--mcp-anonymous", "--mcp-user-id", "u1").Code);
        var (Code, Out, Err) = Run("what-changes", "--help");
        Assert.Equal(0, Code);
        Assert.Equal(Program.Usage, Out);
        Assert.Empty(Err);
    }
    [Theory]
    [InlineData("{", false)]
    [InlineData("{\"bad\":true}", false)]
    [InlineData("{\"answer_text\":null}", false)]
    [InlineData("{\"spans\":null}", false)]
    [InlineData("{\"spans\":{\"bad\":true}}", false)]
    [InlineData("{\"spans\":{\"messages\":5}}", false)]
    [InlineData("{\"spans\":true}", true)]
    [InlineData("{\"spans\":{\"default\":true,\"tool_calls\":false,\"http\":true}}", true)]
    [InlineData("null", true)]
    [InlineData("false", true)]
    [InlineData("[]", true)]
    public void CapturePolicyShape(string policy, bool valid)
    {
        var (Code, _, Err) = Run("check", Fixture("pass"), "--capture-policy", policy);
        Assert.Equal(valid ? 0 : 2, Code);
        if (!valid) Assert.Contains("argument --capture-policy:", Err);
    }
    [Fact]
    public void OverrideOnlyClientEvent()
    {
        var schema = Write("client.json", """{"$id":"https://example.com/client","$defs":{"ai_custom_client":{"required":["custom"]}}}""");
        var capture = Write("custom.jsonl", """{"event":"ai_custom_client","anonymousId":"a","properties":{"source":"client"}}""");
        var (Code, Out, _) = Run("check", capture, "--client-schema", schema, "--no-ai-events");
        Assert.Equal(1, Code);
        Assert.Contains("(client schema): properties: missing required 'custom'", Out);
        Assert.Contains("legacy or other events (no wrapperLibrary): {}", Out);
    }
    [Fact]
    public void PolicyCoercionAndNormalizedKeysMatchNode()
    {
        var policy = Arguments.Parse(["a", "--capture-policy", """{"answer_text":false,"answerText":true,"call_reason":true,"error_message":true,"spans":{"tool_calls":false,"toolCalls":true}}"""], true).Policy();
        Assert.True(policy.Keeps("prompt_text"));
        Assert.True(policy.Keeps("call_reason"));
        Assert.True(policy.Keeps("error_message"));
        Assert.False(policy.Keeps("output_text"));
        Assert.True(Arguments.Parse(["a", "--capture-policy", "[]"], true).Policy().Keeps("prompt_text"));
        Assert.False(Arguments.Parse(["a", "--capture-policy", "false", "--capture-content"], true).Policy().Keeps("prompt_text"));
    }
    [Fact]
    public void NumericSchemaComparisonsKeepLargeIntegersExact()
    {
        var huge = BigInteger.Pow(10, 400);
        Assert.True(Json.CompareNumbers(huge, double.PositiveInfinity) < 0);
        Assert.True(Json.CompareNumbers(double.NegativeInfinity, -huge) < 0);
        Assert.True(Json.CompareNumbers(new BigInteger(-1), -1.5) > 0);
        Assert.False(Json.Equal(true, BigInteger.One));
        Assert.False(Json.Equal(double.NaN, double.NaN));
        var schema = Write("numbers.json", """{"$id":"https://example.com/n","$defs":{"e":{"properties":{"a":{"minimum":9007199254740993},"b":{"maximum":9007199254740993},"c":{"minimum":NaN}}}}}""");
        var schemas = new Schemas(schema);
        Assert.Equal(["properties.a: less than 9007199254740993", "properties.b: greater than 9007199254740993"],
            schemas.Errors(schemas.Spec, "e", Json.Parse("""{"a":9007199254740992,"b":9007199254740994,"c":0}""")));
    }
    [Theory]
    [InlineData("review_paused_only.jsonl", 0)]
    [InlineData("review_paused_duplicate_client.jsonl", 1)]
    public void PausedJoins(string capture, int code) => Assert.Equal(code, Run("check", Data(capture), "--expect-joins").Code);
    public void Dispose() => Directory.Delete(_temp, true);
}
