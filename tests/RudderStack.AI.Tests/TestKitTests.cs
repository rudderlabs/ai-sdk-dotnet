using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using RudderStack.AI.TestKit;
using Xunit;

namespace RudderStack.AI.Tests;

public class TestKitTests
{
    private static readonly string Uuid1 = Guid.NewGuid().ToString();
    private static readonly string Uuid2 = Guid.NewGuid().ToString();

    // --- JsonDiff

    [Theory]
    [InlineData("0", "0.0", true)]
    [InlineData("0", "-0", true)]
    [InlineData("1e2", "100", true)]
    [InlineData("1.50", "15e-1", true)]
    [InlineData("100", "1E+2", true)]
    [InlineData("0.00000008", "0.000000080000000000000001", false)]
    [InlineData("100", "101", false)]
    [InlineData("1", "-1", false)]
    public void JsonDiff_ExactNumbersKeepPrecision(string expected, string actual, bool equal)
    {
        using var e = JsonDocument.Parse(expected);
        using var a = JsonDocument.Parse(actual);
        Assert.Equal(equal, JsonDiff.Differences(e.RootElement, a.RootElement, exactNumbers: true).Count == 0);
    }

    [Fact]
    public void JsonDiff_ToleratesRoundingWhenNotExact()
    {
        using var e = JsonDocument.Parse("0.00000008");
        using var a = JsonDocument.Parse("0.000000080000000000000001");
        Assert.Empty(JsonDiff.Differences(e.RootElement, a.RootElement, exactNumbers: false));
    }

    // --- EventNormalizer

    [Fact]
    public void Normalizer_ReplacesIdsAndTimings()
    {
        var conversation = Guid.NewGuid().ToString();
        var normalized = EventNormalizer.Normalize(
        [
            Track("ai_user_prompt_created", new JsonObject { ["interaction_id"] = Uuid1, ["conversation_id"] = Uuid1 }),
            Track("ai_response_received", new JsonObject
            {
                ["interaction_id"] = Uuid1,
                ["conversation_id"] = conversation,
                ["latency_ms"] = 812,
                ["time_to_first_token_ms"] = -1,
                ["tool_breakdown"] = new JsonArray(new JsonObject { ["tool_name"] = "t", ["duration_ms"] = 5, ["max_duration_ms"] = 4 }),
            }),
            Track("ai_task_started", new JsonObject { ["interaction_id"] = Uuid2, ["parent_interaction_id"] = Uuid1, ["conversation_id"] = "conv_x" }),
        ]);

        Assert.Equal("$int1", Prop(normalized[0], "interaction_id"));
        Assert.Equal("$int1", Prop(normalized[0], "conversation_id")); // one-shot: conversation is the interaction
        Assert.Equal("$int1", Prop(normalized[1], "interaction_id"));
        Assert.Equal("$conv1", Prop(normalized[1], "conversation_id"));
        Assert.Equal("<number>", Prop(normalized[1], "latency_ms"));
        Assert.Equal(-1, normalized[1]["properties"]!["time_to_first_token_ms"]!.GetValue<int>());
        var breakdown = normalized[1]["properties"]!["tool_breakdown"]![0]!;
        Assert.Equal("<number>", breakdown["duration_ms"]!.GetValue<string>());
        Assert.Equal("<number>", breakdown["max_duration_ms"]!.GetValue<string>());
        Assert.Equal("$int2", Prop(normalized[2], "interaction_id"));
        Assert.Equal("$int1", Prop(normalized[2], "parent_interaction_id"));
        Assert.Equal("conv_x", Prop(normalized[2], "conversation_id"));
    }

    [Fact]
    public void Normalizer_KeepsOnlyComparedEnvelopeAndContext()
    {
        var context = WrapperContext("manual");
        context["wrapperLibrary"]!["wrapperLibrary"] = new JsonObject { ["name"] = "outer-lib", ["version"] = "9.9.9" };
        context["page"] = new JsonObject { ["path"] = "/x" };
        var call = new RecordedTrack(null, "anon_1", "ai_llm_response_received",
            new JsonObject { ["interaction_id"] = "i_1", ["call_index"] = 2, ["latency_ms"] = 7 }, context, "2026-12-03T00:00:00Z");

        var normalized = EventNormalizer.Normalize([call]).Single();
        var expected = JsonNode.Parse("""
            {
              "event": "ai_llm_response_received",
              "anonymousId": "anon_1",
              "properties": { "interaction_id": "i_1", "latency_ms": "<number>" },
              "context": {
                "wrapperLibrary": {
                  "specVersion": "0.4.0",
                  "integration": "manual",
                  "wrapperLibrary": { "name": "outer-lib", "version": "9.9.9" }
                },
                "page": { "path": "/x" }
              }
            }
            """);
        Assert.True(JsonNode.DeepEquals(expected, normalized), normalized.ToJsonString());

        var perCall = EventNormalizer.Normalize([call], perCallContent: true, exactCallTiming: true).Single();
        Assert.Equal(2, perCall["properties"]!["call_index"]!.GetValue<int>());
        Assert.Equal(7, perCall["properties"]!["latency_ms"]!.GetValue<int>());
    }

    // --- Applicability

    [Fact]
    public void Applicability_SkipsNotApplicableDotnet()
    {
        var c = Case("""{ "name": "a", "not_applicable": { "go": "y", "dotnet": "x" } }""");

        Assert.Equal("x", c.NotApplicableReason);
        Assert.Equal("x", Applicability.Check("t.json", c, new OpRegistry(), [])?.Reason);
    }

    [Fact]
    public void Applicability_SkipsSdksWithoutDotnet()
    {
        var c = Case("""{ "name": "a", "sdks": ["node", "python"] }""");

        Assert.Equal(["node", "python"], c.Sdks);
        Assert.Equal("case runs only on node, python", Applicability.Check("t.json", c, new OpRegistry(), [])?.Reason);
        Assert.Null(Applicability.Check("t.json", Case("""{ "name": "b", "sdks": ["go", "dotnet"] }"""), new OpRegistry(), []));
        Assert.Null(Case("""{ "name": "c" }""").Sdks);
    }

    [Fact]
    public void Applicability_SkipsUnregisteredOpInNestedSteps()
    {
        var ops = new OpRegistry();
        ops.Register("interaction", ["options", "steps"], NoOp);
        ops.Register("call", ["api", "params", "during"], NoOp);
        var supported = Case("""
            { "name": "a", "steps": [{ "op": "interaction", "options": {}, "steps": [{ "op": "call", "api": "openai.chat", "params": {} }] }] }
            """);
        var nested = Case("""
            { "name": "b", "steps": [{ "op": "interaction", "steps": [{ "op": "call", "during": [{ "op": "set_intent", "value": "x" }] }] }] }
            """);

        Assert.Null(Applicability.Check("t.json", supported, ops, []));
        Assert.Equal("op set_intent has no .NET handler", Applicability.Check("t.json", nested, ops, [])?.Reason);
    }

    [Fact]
    public void Applicability_SkipsUndeclaredStepField()
    {
        var ops = new OpRegistry();
        ops.Register("call", ["api", "params"], NoOp);
        var c = Case("""{ "name": "a", "steps": [{ "op": "call", "api": "openai.chat", "params": {}, "wrap_twice": true }] }""");

        Assert.Equal("op call field wrap_twice has no .NET support", Applicability.Check("t.json", c, ops, [])?.Reason);
    }

    [Fact]
    public void Applicability_ListedCaseSkipsWithListReason()
    {
        var c = Case("""{ "name": "a", "steps": [] }""");

        var skip = Applicability.Check("t.json", c, new OpRegistry(), [new SkipEntry("t.json", "a", "platform limit")]);

        Assert.Equal("platform limit", skip?.Reason);
        Assert.Null(Applicability.Check("other.json", c, new OpRegistry(), [new SkipEntry("t.json", "a", "platform limit")]));
    }

    [Fact]
    public void Applicability_FlagsStaleListEntries()
    {
        var stale = Applicability.StaleEntries(
        [
            new SkipEntry("conformance-v0.4.json", "task_basic", "kept"),
            new SkipEntry("conformance-v0.4.json", "no such case", "gone"),
            new SkipEntry("no-such-fixture.json", "x", "gone"),
            new SkipEntry("pause-segments-v0.1.json", "past-cap-local-key-later-results-routed", "the fixture skips it already"),
        ]);

        Assert.Equal(3, stale.Count);
        Assert.Contains(stale, s => s.Contains("no such case", StringComparison.Ordinal));
        Assert.Contains(stale, s => s.Contains("no-such-fixture.json", StringComparison.Ordinal));
        Assert.Contains(stale, s => s.Contains("past-cap-local-key-later-results-routed", StringComparison.Ordinal));
    }

    [Fact]
    public void SkipList_HasNoStaleEntries() => Assert.Empty(Applicability.StaleEntries());

    // --- MockLlmHandler

    [Fact]
    public async Task MockLlm_ServesSseThenHangs()
    {
        using var llm = new MockLlmHandler();
        llm.Script("openai.chat", Json("""
            { "sse": [{ "data": { "id": "c1", "choices": [] } }, { "event": "done", "data": "[DONE]" }], "hang_after": true }
            """));
        using var http = new HttpClient(llm);
        using var cts = new CancellationTokenSource();

        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri("http://mock.test/v1/chat/completions"))
        {
            Content = new StringContent("{}"),
        };
        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cts.Token);
        using var reader = new StreamReader(await response.Content.ReadAsStreamAsync(cts.Token));
        Assert.Equal("text/event-stream", response.Content.Headers.ContentType?.MediaType);
        Assert.Equal("""data: {"id":"c1","choices":[]}""", await reader.ReadLineAsync(cts.Token));
        Assert.Equal("", await reader.ReadLineAsync(cts.Token));
        Assert.Equal("event: done", await reader.ReadLineAsync(cts.Token));
        Assert.Equal("data: [DONE]", await reader.ReadLineAsync(cts.Token));
        Assert.Equal("", await reader.ReadLineAsync(cts.Token));

        var next = reader.ReadLineAsync(cts.Token).AsTask();
        await Task.Delay(100, TestContext.Current.CancellationToken);
        Assert.False(next.IsCompleted);
        await cts.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => next);
    }

    [Fact]
    public async Task MockLlm_ServesJsonInOrderAndRecordsRequests()
    {
        using var llm = new MockLlmHandler();
        llm.Script("openai.chat",
            Json("""{ "json": { "id": "first" } }"""),
            Json("""{ "status": 429, "headers": { "x-litellm-response-cost": "0.5" }, "json": { "error": { "code": "rate_limit_exceeded" } } }"""));
        using var http = new HttpClient(llm);
        var url = new Uri("http://mock.test/v1/chat/completions");

        using var first = await http.PostAsync(url, new StringContent("""{"n":1}"""), TestContext.Current.CancellationToken);
        using var second = await http.PostAsync(url, new StringContent("""{"n":2}"""), TestContext.Current.CancellationToken);
        using var unscripted = await http.PostAsync(url, new StringContent("{}"), TestContext.Current.CancellationToken);
        using var unrouted = await http.PostAsync(new Uri("http://mock.test/v1/embeddings"), new StringContent("{}"), TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        Assert.Equal("application/json", first.Content.Headers.ContentType?.MediaType);
        Assert.Equal("""{"id":"first"}""", await first.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        Assert.Equal(HttpStatusCode.TooManyRequests, second.StatusCode);
        Assert.Equal("0.5", second.Headers.GetValues("x-litellm-response-cost").Single());
        Assert.Equal("1", second.Headers.GetValues("retry-after").Single());
        Assert.Equal(HttpStatusCode.InternalServerError, unscripted.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, unrouted.StatusCode);
        Assert.Equal(
            [
                new RecordedRequest("POST", "/v1/chat/completions", """{"n":1}"""),
                new RecordedRequest("POST", "/v1/chat/completions", """{"n":2}"""),
                new RecordedRequest("POST", "/v1/chat/completions", "{}"),
                new RecordedRequest("POST", "/v1/embeddings", "{}"),
            ],
            llm.Requests);
    }

    [Theory]
    [InlineData("openai.responses", "/v1/responses")]
    [InlineData("anthropic.messages", "/v1/messages")]
    [InlineData("google.generate", "/v1beta/models/gemini-2.5-flash:generateContent")]
    [InlineData("google.generate", "/v1beta1/publishers/google/models/gemini-2.5-flash:generateContent")]
    [InlineData("google.stream", "/v1beta/models/gemini-2.5-flash:streamGenerateContent?alt=sse")]
    public async Task MockLlm_RoutesProviderPaths(string route, string path)
    {
        using var llm = new MockLlmHandler();
        llm.Script(route, Json("""{ "json": { "ok": true } }"""));
        using var http = new HttpClient(llm);

        using var response = await http.PostAsync(new Uri("http://mock.test" + path), new StringContent("{}"), TestContext.Current.CancellationToken);

        Assert.Equal("""{"ok":true}""", await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task MockLlm_HangBlocksUntilCancelled()
    {
        using var llm = new MockLlmHandler();
        llm.Script("anthropic.messages", Json("""{ "hang": true }"""));
        using var http = new HttpClient(llm);
        using var cts = new CancellationTokenSource();

        var send = http.PostAsync(new Uri("http://mock.test/v1/messages"), new StringContent("{}"), cts.Token);
        await Task.Delay(100, TestContext.Current.CancellationToken);
        Assert.False(send.IsCompleted);
        await cts.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => send);
    }

    // --- SchemaValidator

    [Fact]
    public void SchemaValidator_AcceptsValidEvent() => Assert.Empty(SchemaValidator.Errors(UserAction("manual").ToWire()));

    [Fact]
    public void SchemaValidator_RejectsUnknownIntegration()
    {
        var errors = SchemaValidator.Errors(UserAction("langchain").ToWire());

        Assert.Equal(["wrapperLibrary.integration is langchain"], errors);
    }

    [Fact]
    public void SchemaValidator_RejectsSchemaViolations()
    {
        var noActionType = new RecordedTrack("u", null, "ai_user_action",
            new JsonObject { ["interaction_id"] = Uuid1, ["conversation_id"] = "c" }, WrapperContext("manual"), null);
        var declaredWithoutToolName = new RecordedTrack("u", null, "order_looked_up",
            new JsonObject { ["interaction_id"] = Uuid1, ["conversation_id"] = "c", ["tool_status"] = "success" }, WrapperContext("manual"), null);
        var unknownReserved = new RecordedTrack("u", null, "ai_unknown",
            new JsonObject { ["interaction_id"] = Uuid1 }, WrapperContext("manual"), null);

        Assert.NotEmpty(SchemaValidator.Errors(noActionType.ToWire()));
        Assert.NotEmpty(SchemaValidator.Errors(declaredWithoutToolName.ToWire()));
        Assert.Equal(["unknown event ai_unknown"], SchemaValidator.Errors(unknownReserved.ToWire()));
    }

    // --- FixtureException

    [Fact]
    public void FixtureException_BuildsCauseAndLastErrorChains()
    {
        var cases = FixtureLoader.Load("classify-errors-v0.1.json").Cases;
        var byCause = FixtureException.FromJson(cases.Single(c => c.Name == "six-deep cause").Json.GetProperty("error"));
        var byLastError = FixtureException.FromJson(cases.Single(c => c.Name == "six-deep lastError").Json.GetProperty("error"));

        var links = 0;
        var deepest = byCause;
        for (; deepest.Cause is { } next; deepest = next, links++)
        {
            Assert.Same(next, deepest.InnerException);
            Assert.Null(deepest.LastError);
        }
        Assert.Equal(6, links);
        Assert.Equal(429, deepest.Status);

        links = 0;
        var last = byLastError;
        for (; last.LastError is { } next; last = next, links++)
        {
            Assert.Null(last.Cause);
            Assert.Null(last.InnerException);
        }
        Assert.Equal(6, links);
        Assert.Equal(429, last.Status);
    }

    [Fact]
    public void FixtureException_MapsErrorFields()
    {
        var native = FixtureException.FromJson(Json("""{ "name": "Error", "code": "ENOENT", "errno": -2 }"""));
        var context = FixtureException.FromJson(Json("""{ "status": 400, "message": "prompt is too long", "body": { "error": { "message": "m" } } }"""));
        var nested = FixtureException.FromJson(Json("""{ "error": { "code": "provider_specific_failure" } }"""));

        Assert.Equal(("Error", "ENOENT", -2), (native.Name, native.Code, native.Errno));
        Assert.Null(native.Status);
        Assert.Equal("", native.Message);
        Assert.Equal(400, context.Status);
        Assert.Equal("prompt is too long", context.Message);
        Assert.Equal("m", context.Body?.GetProperty("error").GetProperty("message").GetString());
        Assert.Equal("provider_specific_failure", nested.Error?.GetProperty("code").GetString());
        Assert.Null(nested.Body);
    }

    // --- ScenarioRunner

    [Fact]
    public async Task ScenarioRunner_RunsStepsAndMatchesExpected()
    {
        JsonElement? config = null;
        var ops = FakeOps();
        ops.UseConfigApplier((_, c) =>
        {
            config = c.Clone();
            return Task.CompletedTask;
        });

        await new ScenarioRunner(ops).RunAsync("t.json", Scenario(expectedActionType: "copied_response"));

        Assert.True(config?.GetProperty("emit_llm_calls").GetBoolean());
    }

    [Fact]
    public async Task ScenarioRunner_FailsOnMismatch()
    {
        var ops = FakeOps();
        ops.UseConfigApplier((_, _) => Task.CompletedTask);

        var error = await Assert.ThrowsAsync<InvalidOperationException>(
            () => new ScenarioRunner(ops).RunAsync("t.json", Scenario(expectedActionType: "shared")));

        Assert.Contains("[0].properties.action_type: expected \"shared\", got \"copied_response\"", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ScenarioRunner_FailsOnSchemaError()
    {
        var ops = FakeOps();
        ops.UseConfigApplier((_, _) => Task.CompletedTask);

        var error = await Assert.ThrowsAsync<InvalidOperationException>(
            () => new ScenarioRunner(ops).RunAsync("t.json", Scenario(expectedActionType: "copied_response", integration: "langchain")));

        Assert.Contains("wrapperLibrary.integration is langchain", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ScenarioRunner_ConfigWithoutApplier_Fails()
    {
        var error = await Assert.ThrowsAsync<InvalidOperationException>(
            () => new ScenarioRunner(FakeOps()).RunAsync("t.json", Scenario(expectedActionType: "copied_response")));

        Assert.Contains("config", error.Message, StringComparison.Ordinal);
        Assert.Contains("UseConfigApplier", error.Message, StringComparison.Ordinal);
    }

    // --- helpers

    private static readonly Func<StepContext, JsonElement, Task> NoOp = (_, _) => Task.CompletedTask;

    private static JsonElement Json(string json) => JsonSerializer.Deserialize<JsonElement>(json);

    private static FixtureCase Case(string json) => FixtureLoader.Parse("t.json", $$"""{ "cases": [{{json}}] }""").Cases.Single();

    private static string? Prop(JsonObject e, string key) => e["properties"]![key]?.GetValue<string>();

    private static JsonObject WrapperContext(string integration) => new()
    {
        ["library"] = new JsonObject { ["name"] = "RudderAnalytics.NET", ["version"] = "2.0.3" },
        ["wrapperLibrary"] = new JsonObject
        {
            ["name"] = RudderStackAI.LibraryName,
            ["version"] = RudderStackAI.Version,
            ["specVersion"] = RudderStackAI.SpecVersion,
            ["integration"] = integration,
        },
    };

    private static RecordedTrack Track(string name, JsonObject properties) =>
        new("u", null, name, properties, WrapperContext("manual"), "2026-12-03T00:00:00Z");

    private static RecordedTrack UserAction(string integration, string? reply = null)
    {
        var properties = new JsonObject { ["interaction_id"] = Uuid1, ["conversation_id"] = "conv_1", ["action_type"] = "copied_response" };
        if (reply is not null) properties["reply_id"] = reply;
        return new RecordedTrack("user_1", null, "ai_user_action", properties, WrapperContext(integration), "2026-12-03T00:00:00Z");
    }

    // `group` runs nested steps; `act` asks the mock LLM, then records one ai_user_action carrying the reply's id.
    private static OpRegistry FakeOps()
    {
        var ops = new OpRegistry();
        ops.Register("group", ["steps"], (ctx, step) => ctx.RunStepsAsync(step.GetProperty("steps")));
        ops.Register("act", ["integration"], async (ctx, step) =>
        {
            using var http = new HttpClient(ctx.Llm, disposeHandler: false);
            using var response = await http.PostAsync(new Uri("http://mock.test/v1/chat/completions"), new StringContent("{}"));
            var reply = JsonSerializer.Deserialize<JsonElement>(await response.Content.ReadAsStringAsync());
            ctx.Record(UserAction(step.GetProperty("integration").GetString()!, reply.GetProperty("id").GetString()));
        });
        return ops;
    }

    private static FixtureCase Scenario(string expectedActionType, string integration = "manual") => Case($$"""
        {
          "name": "fake",
          "description": "one fake op through the mock",
          "config": { "emit_llm_calls": true },
          "replies": { "openai.chat": [{ "json": { "id": "chatcmpl_1" } }] },
          "steps": [{ "op": "group", "steps": [{ "op": "act", "integration": "{{integration}}" }] }],
          "expected": [{
            "event": "ai_user_action",
            "userId": "user_1",
            "properties": { "interaction_id": "$int1", "conversation_id": "conv_1", "action_type": "{{expectedActionType}}", "reply_id": "chatcmpl_1" },
            "context": { "wrapperLibrary": { "specVersion": "0.4.0", "integration": "{{integration}}" } }
          }]
        }
        """);
}
