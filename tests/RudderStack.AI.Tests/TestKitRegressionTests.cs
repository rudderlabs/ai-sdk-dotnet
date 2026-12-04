using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using RudderStack.AI.TestKit;
using Xunit;

namespace RudderStack.AI.Tests;

public class TestKitRegressionTests
{
    public static TheoryData<string, string, bool> ProviderReplies
    {
        get
        {
            var data = new TheoryData<string, string, bool>();
            foreach (var (route, path) in new[]
            {
                ("openai.chat", "/v1/chat/completions"),
                ("openai.responses", "/v1/responses"),
                ("anthropic.messages", "/v1/messages"),
                ("google.generate", "/v1beta/models/g:generateContent"),
                ("google.generate", "/v1beta1/publishers/google/models/g:generateContent"),
                ("google.stream", "/v1beta/models/g:streamGenerateContent?alt=sse"),
            })
            {
                data.Add(route, path, false);
                data.Add(route, path, true);
            }
            return data;
        }
    }

    [Theory]
    [MemberData(nameof(ProviderReplies))]
    public async Task MockLlm_SyncAndAsyncShareScriptAndRecording(string route, string path, bool sse)
    {
        using var llm = new MockLlmHandler();
        var reply = JsonSerializer.Deserialize<JsonElement>(sse
            ? """{"sse":[{"data":"[DONE]"}]}"""
            : """{"json":{"ok":true}}""");
        llm.Script(route, reply, reply);
        using var http = new HttpClient(llm);
        using var request = new HttpRequestMessage(HttpMethod.Post, "http://mock.test" + path)
        {
            Content = new StringContent("sync"),
        };
        using var sync = http.Send(request, HttpCompletionOption.ResponseHeadersRead, TestContext.Current.CancellationToken);
        using var asyncResponse = await http.PostAsync(new Uri("http://mock.test" + path), new StringContent("async"), TestContext.Current.CancellationToken);
        var expected = sse ? "data: [DONE]\n\n" : """{"ok":true}""";
        Assert.Equal(HttpStatusCode.OK, sync.StatusCode);
        Assert.Equal(expected, await sync.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        Assert.Equal(expected, await asyncResponse.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        Assert.Equal(sse ? "text/event-stream" : "application/json", sync.Content.Headers.ContentType?.MediaType);
        using var exhaustedRequest = new HttpRequestMessage(HttpMethod.Post, "http://mock.test" + path);
        using var exhausted = http.Send(exhaustedRequest, TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.InternalServerError, exhausted.StatusCode);
        Assert.Equal(new RecordedRequest("POST", path, "sync"), llm.Requests[0]);
        Assert.Equal(new RecordedRequest("POST", path, "async"), llm.Requests[1]);
        Assert.Equal(3, llm.Requests.Count);
    }

    [Fact]
    public async Task MockLlm_SyncHangCancels()
    {
        using var llm = new MockLlmHandler();
        llm.Script("openai.chat", JsonSerializer.Deserialize<JsonElement>("""{"hang":true}"""));
        using var http = new HttpClient(llm);
        using var cancellation = new CancellationTokenSource();
        using var request = new HttpRequestMessage(HttpMethod.Post, "http://mock.test/v1/chat/completions");
        var send = Task.Run(() => http.Send(request, cancellation.Token), TestContext.Current.CancellationToken);
        // Wait for the request to reach the handler before cancelling it.
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        while (llm.Requests.Count == 0 && !send.IsCompleted) await Task.Delay(10, timeout.Token);
        Assert.False(send.IsCompleted);
        await cancellation.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => send);
        Assert.Single(llm.Requests);
    }

    [Theory]
    [InlineData("ids")]
    [InlineData("id_fields")]
    [InlineData("surface")]
    [InlineData("source")]
    [InlineData("service_tier")]
    [InlineData("usage_entry")]
    [InlineData("tool_entry")]
    [InlineData("gen_ai_message")]
    [InlineData("gen_ai_message_part")]
    [InlineData("gen_ai_tool_call")]
    [InlineData("mcp_fields")]
    [InlineData("mcp_error_type")]
    [InlineData("request_context")]
    [InlineData("sample_rate")]
    public void SchemaValidator_RejectsReusableDefinitionAsEvent(string name) => Assert.Equal(["unknown event " + name], SchemaValidator.Errors(Track(name, new JsonObject
    {
        ["interaction_id"] = "i",
        ["conversation_id"] = "c",
        ["model"] = "m",
        ["call_count"] = 1,
        ["input_tokens"] = 1,
        ["output_tokens"] = 1,
        ["total_tokens"] = 2,
        ["tool_name"] = "t",
        ["role"] = "user",
        ["parts"] = new JsonArray(),
        ["type"] = "text",
        ["name"] = "t",
    }).ToWire()));

    [Fact]
    public void SchemaValidator_AcceptsCustomerNamedToolAndRejectsReservedHelper()
    {
        var properties = new JsonObject { ["interaction_id"] = "i", ["conversation_id"] = "c", ["tool_name"] = "lookup", ["tool_status"] = "success" };
        Assert.Empty(SchemaValidator.Errors(Track("order_looked_up", properties).ToWire()));
        Assert.Empty(SchemaValidator.Errors(Track("ids", properties).ToWire()));
        Assert.Equal(["unknown event mcp_fields"], SchemaValidator.Errors(Track("mcp_fields", properties).ToWire()));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Normalizer_SpanSummarySharesIdsWithCallsInSpanEmissionOrder(bool callFirst)
    {
        var parent = Span("0000000000000001", null);
        var child = Span("0000000000000002", "0000000000000001");
        var call = Track("ai_llm_response_received", new JsonObject { ["span_id"] = "0000000000000002" });
        var events = callFirst ? new[] { call, child, parent } : [child, parent, call];
        var normalized = EventNormalizer.Normalize(events);
        var summary = normalized.Single(e => e["event"]!.GetValue<string>() == "ai_otel_span" && e["properties"]!["span_name"]!.GetValue<string>() == "0000000000000002");
        var expected = JsonNode.Parse("""
            {"event":"ai_otel_span","userId":"u","properties":{
              "trace_id":"$trace1","span_id":"$span1","parent_span_id":"$span2",
              "span_name":"0000000000000002","span_kind":"client","status_code":"ok","duration_ms":"<number>",
              "gen_ai":{"operation_name":"chat"},"span_source":"wrapper"
            }}
            """);
        Assert.True(JsonNode.DeepEquals(expected, summary), summary.ToJsonString());
        Assert.Equal("$span1", normalized.Single(e => e["event"]!.GetValue<string>() == "ai_llm_response_received")["properties"]!["span_id"]!.GetValue<string>());
        Assert.Null(normalized.Single(e => e["properties"]?["span_name"]?.GetValue<string>() == "0000000000000001")["properties"]!["parent_span_id"]);
        Assert.Equal(12, child.Properties["duration_ms"]!.GetValue<int>());
        Assert.True(child.Properties.ContainsKey("otlp"));
    }

    [Fact]
    public void Normalizer_MatchesSharedSpanJoinFixtureAndPreservesUnjoinedTraceIds()
    {
        var expected = FixtureLoader.Load("conformance-v0.4.json").Cases.Single(c => c.Name == "openai_emit_spans_join")
            .Json.GetProperty("expected");
        var events = expected.EnumerateArray().Select(e => new RecordedTrack(
            e.GetProperty("userId").GetString(), null, e.GetProperty("event").GetString()!,
            JsonNode.Parse(e.GetProperty("properties").GetRawText())!.AsObject(),
            e.TryGetProperty("context", out var context) ? JsonNode.Parse(context.GetRawText())!.AsObject() : [],
            "2026-12-03T00:00:00Z")).ToArray();
        foreach (var e in events)
        {
            if (e.Properties["interaction_id"]?.GetValue<string>() == "$int1") e.Properties["interaction_id"] = "11111111-1111-4111-8111-111111111111";
            if (e.Properties["span_id"]?.GetValue<string>() == "$span1") e.Properties["span_id"] = "0000000000000001";
            if (e.Event == "ai_otel_span")
            {
                e.Properties["trace_id"] = "1234567890abcdef1234567890abcdef";
                e.Properties["duration_ms"] = 10;
                e.Properties["schema_version"] = "0.1";
                e.Properties["start_time"] = "2026-12-03T00:00:00Z";
                e.Properties["end_time"] = "2026-12-03T00:00:01Z";
                e.Properties["otlp"] = Span("0000000000000001", null).Properties["otlp"]!.DeepClone();
            }
        }
        var actual = new JsonArray([.. EventNormalizer.Normalize(events)]);
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(expected.GetRawText()), actual), actual.ToJsonString());
        var unjoined = Track("ai_response_received", new JsonObject { ["trace_id"] = "trace-1" });
        Assert.Equal("trace-1", EventNormalizer.Normalize([unjoined]).Single()["properties"]!["trace_id"]!.GetValue<string>());
    }

    [Fact]
    public async Task MockLlm_SyncSseHangEndsOnDispose()
    {
        using var llm = new MockLlmHandler();
        llm.Script("openai.chat", JsonSerializer.Deserialize<JsonElement>("""{"sse":[{"data":"[DONE]"}],"hang_after":true}"""));
        using var http = new HttpClient(llm);
        using var request = new HttpRequestMessage(HttpMethod.Post, "http://mock.test/v1/chat/completions");
        using var response = http.Send(request, HttpCompletionOption.ResponseHeadersRead, TestContext.Current.CancellationToken);
        using var stream = response.Content.ReadAsStream(TestContext.Current.CancellationToken);
        var prefix = new byte[14];
        Assert.Equal(prefix.Length, stream.Read(prefix));
        Assert.Equal("data: [DONE]\n\n", System.Text.Encoding.UTF8.GetString(prefix));
        var read = Task.Run(() => stream.Read(new byte[1]), TestContext.Current.CancellationToken);
        llm.Dispose();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => read.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));
    }

    private static RecordedTrack Span(string id, string? parent) => Track("ai_otel_span", new JsonObject
    {
        ["schema_version"] = "0.1",
        ["trace_id"] = "1234567890abcdef1234567890abcdef",
        ["span_id"] = id,
        ["parent_span_id"] = parent,
        ["span_name"] = id,
        ["span_kind"] = "client",
        ["status_code"] = "ok",
        ["duration_ms"] = 12,
        ["start_time"] = "2026-12-03T00:00:00Z",
        ["end_time"] = "2026-12-03T00:00:01Z",
        ["gen_ai"] = new JsonObject { ["operation_name"] = "chat" },
        ["otlp"] = JsonNode.Parse("""
            {"resourceSpans":[{"scopeSpans":[{"spans":[{"attributes":[
              {"key":"rudderstack.span_source","value":{"stringValue":"wrapper"}}
            ]}]}]}]}
            """),
    });

    private static RecordedTrack Track(string name, JsonObject properties) => new("u", null, name, properties, new JsonObject
    {
        ["wrapperLibrary"] = new JsonObject
        {
            ["name"] = RudderStackAI.LibraryName,
            ["version"] = RudderStackAI.Version,
            ["specVersion"] = RudderStackAI.SpecVersion,
            ["integration"] = "manual",
        },
    }, "2026-12-03T00:00:00Z");
}
