using Microsoft.Extensions.AI;
using RudderStack.AI.TestKit;
using Xunit;
using static RudderStack.AI.Extensions.AI.Tests.Harness;

namespace RudderStack.AI.Extensions.AI.Tests;

public sealed class ChatClientTests : IDisposable
{
    private static readonly AIFunction LookupOrder = AIFunctionFactory.Create(() => "shipped", "lookup_order", "Looks up an order");

    public ChatClientTests() => RudderStackAI.ResetForTests();

    public void Dispose() => RudderStackAI.ResetForTests();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static IChatClient Tracked(MockLlmHandler llm) => OpenAiOver(llm).AsBuilder().UseFunctionInvocation().UseRudderStack().Build();

    [Fact]
    public async Task ChatClient_RecordsCallUsageAndTools()
    {
        var recorder = Configure();
        using var llm = new MockLlmHandler();
        llm.Script(
            "openai.chat",
            ToolCallReply("c1", "call_1", "lookup_order", usage: """{"prompt_tokens":25,"completion_tokens":12,"total_tokens":37}"""),
            Text("c2", "It shipped", usage: """{"prompt_tokens":35,"completion_tokens":12,"total_tokens":47}"""));
        var client = Tracked(llm);

        var answer = await RudderStackAI.RunInteractionAsync(
            new() { UserId = "u", ConversationId = "conv" },
            _ => client.GetResponseAsync("Where is my refund?", new ChatOptions { Tools = [LookupOrder] }, Ct));

        Assert.Equal("It shipped", answer.Text);
        var p = recorder.Response();
        Assert.Equal(2, (long)p["llm_call_count"]!);
        Assert.Equal(1, (long)p["tool_call_count"]!);
        Assert.Equal(60, (long)p["total_input_tokens"]!);
        Assert.Equal(24, (long)p["total_output_tokens"]!);
        Assert.Equal("openai", (string?)p["primary_provider"]);
        Assert.Equal("success", (string?)p["response_status"]);
        Assert.Equal("microsoft-extensions-ai", (string?)recorder.Tracks[0]["context"]!["wrapperLibrary"]!["integration"]);
    }

    [Fact]
    public async Task ChatClientStream_EarlyBreak_RecordsCancelled()
    {
        var recorder = Configure();
        using var llm = new MockLlmHandler();
        llm.Script("openai.chat", Stream("c1", Delta("""{"role":"assistant","content":"Hel"}"""), Delta("""{"content":"lo"}"""), Delta("{}", "stop"), UsageChunk));
        var client = Tracked(llm);

        await RudderStackAI.RunInteractionAsync(new() { UserId = "u" }, async _ =>
        {
            await foreach (var unused in client.GetStreamingResponseAsync("hi", cancellationToken: Ct))
            {
                break;
            }
        });

        var p = recorder.Response();
        Assert.Equal(1, (long)p["llm_call_count"]!);
        Assert.Equal("cancelled", (string?)p["response_status"]);
        Assert.Equal("cancelled", (string?)p["error_type"]);
        Assert.False(p.ContainsKey("total_cost_usd"));
        Assert.NotNull(p["time_to_first_token_ms"]);
    }

    [Fact]
    public async Task ChatClient_OutsideInteraction_EachCallOwnAnswer()
    {
        var recorder = Configure();
        using var llm = new MockLlmHandler();
        llm.Script("openai.chat", Text("c1", "one"), Text("c2", "two"));
        var client = Tracked(llm);

        await client.GetResponseAsync("a", cancellationToken: Ct);
        await client.GetResponseAsync("b", cancellationToken: Ct);

        var answers = recorder.Named("ai_response_received");
        Assert.Equal(2, answers.Count);
        Assert.All(answers, a => Assert.Equal(1, (long)a["llm_call_count"]!));
        Assert.NotEqual((string?)answers[0]["interaction_id"], (string?)answers[1]["interaction_id"]);
    }

    [Fact]
    public async Task ChatClientStream_CreatedOutsideReadInside_BindsAtFirstRead()
    {
        var recorder = Configure();
        using var llm = new MockLlmHandler();
        llm.Script("openai.chat", Stream("c1", Delta("""{"role":"assistant","content":"Hi"}"""), Delta("{}", "stop"), UsageChunk));
        var client = Tracked(llm);

        var stream = client.GetStreamingResponseAsync("hi", cancellationToken: Ct);
        await RudderStackAI.RunInteractionAsync(new() { UserId = "u" }, async _ =>
        {
            await foreach (var unused in stream) { }
        });

        var p = recorder.Response();
        Assert.Equal(1, (long)p["llm_call_count"]!);
    }

    [Fact]
    public async Task ChatClient_NoUsage_UnpricedNoCostField()
    {
        var recorder = Configure();
        RudderStackAI.RegisterPrice("gpt-4.1-mini", new ModelPrice(1, 2));
        using var llm = new MockLlmHandler();
        llm.Script("openai.chat", Text("c1", "hi", usage: null));
        var client = Tracked(llm);

        await RudderStackAI.RunInteractionAsync(new() { UserId = "u" }, _ => client.GetResponseAsync("hi", cancellationToken: Ct));

        var p = recorder.Response();
        Assert.False(p.ContainsKey("total_cost_usd"));
        Assert.False(p["usage_breakdown"]![0]!.AsObject().ContainsKey("cost_usd"));
    }

    [Fact]
    public async Task ChatClient_ReasoningTokens_SubsetOfOutput()
    {
        var recorder = Configure();
        using var llm = new MockLlmHandler();
        llm.Script("openai.chat", Text("c1", "hi", usage: """{"prompt_tokens":10,"completion_tokens":50,"total_tokens":60,"completion_tokens_details":{"reasoning_tokens":30}}"""));
        var client = Tracked(llm);

        await RudderStackAI.RunInteractionAsync(new() { UserId = "u" }, _ => client.GetResponseAsync("hi", cancellationToken: Ct));

        var p = recorder.Response();
        Assert.Equal(50, (long)p["total_output_tokens"]!);
        Assert.Equal(60, (long)p["total_tokens"]!);
        Assert.Equal(30, (long)p["total_reasoning_tokens"]!);
    }

    [Fact]
    public async Task ChatClient_CachedInputTokens_SubsetOfInput()
    {
        var recorder = Configure();
        RudderStackAI.RegisterPrice("gpt-4.1-mini", new ModelPrice(1_000_000, 2_000_000, CacheReadPerMillion: 100_000));
        using var llm = new MockLlmHandler();
        llm.Script("openai.chat", Text("c1", "hi", usage: """{"prompt_tokens":20,"completion_tokens":5,"total_tokens":25,"prompt_tokens_details":{"cached_tokens":8}}"""));
        var client = Tracked(llm);

        await RudderStackAI.RunInteractionAsync(new() { UserId = "u" }, _ => client.GetResponseAsync("hi", cancellationToken: Ct));

        var p = recorder.Response();
        Assert.Equal(20, (long)p["total_input_tokens"]!);
        Assert.Equal(8, (long)p["total_cached_input_tokens"]!);
        // 12 uncached at 1 + 8 cached at 0.1 + 5 output at 2.
        Assert.Equal(22.8, (double)p["total_cost_usd"]!, 6);
    }

    private static ChatOptions Forced => new()
    {
        Tools = [AIFunctionFactory.Create(() => "x", "extract")],
        ToolMode = ChatToolMode.RequireSpecific("extract"),
    };

    [Fact]
    public async Task ChatClient_RequiredFunctionNoResult_ExcludedAsStructuredOutput()
    {
        var recorder = Configure();
        using var llm = new MockLlmHandler();
        llm.Script("openai.chat", ToolCallReply("c1", "call_1", "extract", """{"name":"x"}"""));
        var client = OpenAiOver(llm).AsBuilder().UseRudderStack().Build();

        await RudderStackAI.RunInteractionAsync(new() { UserId = "u" }, _ => client.GetResponseAsync("extract", Forced, Ct));

        Assert.Equal(0, (long)recorder.Response()["tool_call_count"]!);
    }

    [Fact]
    public async Task ChatClient_RequiredFunctionWithResult_Counted()
    {
        var recorder = Configure();
        using var llm = new MockLlmHandler();
        llm.Script("openai.chat", ToolCallReply("c1", "call_1", "extract", """{"name":"x"}"""), Text("c2", "done"));
        var client = OpenAiOver(llm).AsBuilder().UseRudderStack().Build();

        await RudderStackAI.RunInteractionAsync(new() { UserId = "u" }, async _ =>
        {
            var first = await client.GetResponseAsync("extract", Forced, Ct);
            var call = first.Messages.SelectMany(m => m.Contents).OfType<FunctionCallContent>().Single();
            List<ChatMessage> history =
            [
                new(ChatRole.User, "extract"),
                new(ChatRole.Assistant, [call]),
                new(ChatRole.Tool, [new FunctionResultContent(call.CallId, "ok")]),
            ];
            await client.GetResponseAsync(history, Forced, Ct);
        });

        Assert.Equal(1, (long)recorder.Response()["tool_call_count"]!);
    }

    [Fact]
    public async Task ChatClientStream_ErrorMidStream_FailedCallKeepsStreamedToolCalls()
    {
        var recorder = Configure();
        var call = new FunctionCallContent("call_1", "lookup_order", new Dictionary<string, object?> { ["id"] = "7" });
        var inner = new FakeChatClient(token => FakeChatClient.Updates(
            [new ChatResponseUpdate(ChatRole.Assistant, [call]) { ResponseId = "r1", ModelId = "gpt-4.1-mini" }],
            new HttpRequestException("boom", null, System.Net.HttpStatusCode.TooManyRequests),
            token));
        var client = inner.AsBuilder().UseRudderStack().Build();

        await Assert.ThrowsAsync<HttpRequestException>(() => RudderStackAI.RunInteractionAsync(new() { UserId = "u" }, async _ =>
        {
            await foreach (var unused in client.GetStreamingResponseAsync("hi", cancellationToken: Ct)) { }
        }));

        var p = recorder.Response();
        Assert.Equal("error", (string?)p["response_status"]);
        Assert.Equal("rate_limit", (string?)p["error_type"]);
        Assert.Equal(1, (long)p["llm_call_count"]!);
        Assert.Equal(1, (long)p["tool_call_count"]!);
    }

    [Fact]
    public async Task ChatClient_ContentFilterFinish_AnswerErrorContentFilter()
    {
        var recorder = Configure();
        using var llm = new MockLlmHandler();
        llm.Script("openai.chat", Completion("c1", """{"role":"assistant","content":null}""", "content_filter"));
        var client = Tracked(llm);

        await RudderStackAI.RunInteractionAsync(new() { UserId = "u" }, _ => client.GetResponseAsync("hi", cancellationToken: Ct));

        var p = recorder.Response();
        Assert.Equal("error", (string?)p["response_status"]);
        Assert.Equal("content_filter", (string?)p["error_type"]);
    }

    [Fact]
    public async Task ChatClient_LengthFinish_AnswerIncompleteLength()
    {
        var recorder = Configure();
        using var llm = new MockLlmHandler();
        llm.Script("openai.chat", Completion("c1", """{"role":"assistant","content":"cut o"}""", "length"));
        var client = Tracked(llm);

        await RudderStackAI.RunInteractionAsync(new() { UserId = "u" }, _ => client.GetResponseAsync("hi", cancellationToken: Ct));

        var p = recorder.Response();
        Assert.Equal("incomplete", (string?)p["response_status"]);
        Assert.Equal("length", (string?)p["finish_reason"]);
    }

    [Fact]
    public async Task ChatClient_FailedAttemptThenSuccess_AnswerSuccess_TwoCalls()
    {
        var recorder = Configure();
        using var llm = new MockLlmHandler();
        llm.Script("openai.chat", Element("""{"status":429,"json":{"error":{"message":"slow down","type":"rate_limit_error"}}}"""), Text("c2", "ok"));
        var client = OpenAiOver(llm).AsBuilder().Use(inner => new RetryOnce(inner)).UseRudderStack().Build();

        await RudderStackAI.RunInteractionAsync(new() { UserId = "u" }, _ => client.GetResponseAsync("hi", cancellationToken: Ct));

        var p = recorder.Response();
        Assert.Equal(2, (long)p["llm_call_count"]!);
        Assert.Equal("success", (string?)p["response_status"]);
        Assert.Equal(1, (long)p["usage_breakdown"]![0]!["error_count"]!);
    }

    [Fact]
    public async Task ChatClient_EmitSpans_WrapperSpanJoinsTheCallEvent()
    {
        var recorder = Configure(o =>
        {
            o.EmitSpans = true;
            o.EmitLlmCalls = true;
        });
        using var llm = new MockLlmHandler();
        llm.Script("openai.chat", Text("c1", "hi"));
        var client = Tracked(llm);

        await RudderStackAI.RunInteractionAsync(new() { UserId = "u" }, _ => client.GetResponseAsync("hi", cancellationToken: Ct));
        await RudderStackAI.FlushAsync(ct: Ct);

        var span = Assert.Single(recorder.Named("ai_otel_span"));
        var call = Assert.Single(recorder.Named("ai_llm_response_received"));
        Assert.Equal((string?)span["span_id"], (string?)call["span_id"]);
        Assert.NotNull(call["span_id"]);
    }

    [Fact]
    public async Task ChatClient_WrappedTwiceOutsideInteraction_RecordsOneAnswer()
    {
        var recorder = Configure();
        using var llm = new MockLlmHandler();
        llm.Script("openai.chat", Text("c1", "one"));
        var client = OpenAiOver(llm).AsBuilder().UseRudderStack().UseRudderStack().Build();

        await client.GetResponseAsync("a", cancellationToken: Ct);
        await RudderStackAI.FlushAsync(ct: Ct);

        var answer = recorder.Response();
        Assert.Equal(1, (long)answer["llm_call_count"]!);
        Assert.Equal(10, (long)answer["total_input_tokens"]!);
    }

    [Fact]
    public async Task ChatClient_WrappedTwiceOutsideInteraction_FailureRecordsOneAnswerAndLeavesNothingOpen()
    {
        var recorder = Configure();
        using var llm = new MockLlmHandler();
        llm.Script("openai.chat", Element("""{"status":400,"json":{"error":{"message":"bad","type":"invalid_request_error"}}}"""));
        var client = OpenAiOver(llm).AsBuilder().UseRudderStack().UseRudderStack().Build();

        await Assert.ThrowsAnyAsync<Exception>(() => client.GetResponseAsync("a", cancellationToken: Ct));
        await RudderStackAI.FlushAsync(ct: Ct);

        var answer = recorder.Response();
        Assert.Equal(1, (long)answer["llm_call_count"]!);
        Assert.Equal("error", (string?)answer["response_status"]);
        Assert.Equal(0, InteractionRegistry.Count);
    }

    [Fact]
    public async Task ChatClientStream_SseErrorEvent_RecordsFailedCallWithCostAndLeavesAppResultAlone()
    {
        var recorder = Configure();
        using var llm = new MockLlmHandler();
        llm.Script("openai.chat", Stream(
            "c1",
            Delta("""{"role":"assistant","content":"Hi"}"""),
            """
            "choices":[],"usage":{"prompt_tokens":10,"completion_tokens":5,"total_tokens":15,"cost":0.5}
            """,
            """
            "error":{"message":"Rate limit reached","type":"rate_limit_error","code":"rate_limit_exceeded"}
            """));
        var client = Tracked(llm);

        var seen = 0;
        await foreach (var unused in client.GetStreamingResponseAsync("hi", cancellationToken: Ct)) seen++;
        await RudderStackAI.FlushAsync(ct: Ct);

        Assert.True(seen > 0);
        var answer = recorder.Response();
        Assert.Equal("error", (string?)answer["response_status"]);
        Assert.Equal("rate_limit", (string?)answer["error_type"]);
        Assert.Equal(10, (long)answer["total_input_tokens"]!);
        Assert.Equal(0.5, (double)answer["total_cost_usd"]!, 6);
    }

    [Fact]
    public async Task ChatClient_RawRepresentationOfAnotherProvider_AddsNothing()
    {
        var recorder = Configure();
        var inner = new FakeChatClient(token => FakeChatClient.Updates(
            [new ChatResponseUpdate(ChatRole.Assistant, "Hi") { RawRepresentation = new { error = "x", usage = new { cost = 9 } } },
             new ChatResponseUpdate { FinishReason = ChatFinishReason.Stop, RawRepresentation = "not a model" }],
            token: token));
        var client = inner.AsBuilder().UseRudderStack().Build();

        await foreach (var unused in client.GetStreamingResponseAsync("hi", cancellationToken: Ct))
        {
        }
        await RudderStackAI.FlushAsync(ct: Ct);

        Assert.Equal("success", (string?)recorder.Response()["response_status"]);
    }

    [Fact]
    public void CallState_Release_DropsBufferedUpdates()
    {
        Configure();
        var (interaction, _) = RudderStackAI.InteractionForCall(null, "t");
        var state = new CallState(interaction, true, DateTimeOffset.UtcNow, null, new RudderStackChatClientOptions());
        state.Observe(new ChatResponseUpdate(ChatRole.Assistant, "Hi"));
        Assert.Single(state.Aggregate().Messages);

        state.Release();

        Assert.Empty(state.Aggregate().Messages);
        interaction.End();
    }

    [Fact]
    public async Task ChatClient_CapturedFunctionResultBytes_NotSent()
    {
        var recorder = Configure(o =>
        {
            o.EmitLlmCalls = true;
            o.CaptureContent = true;
        });
        using var llm = new MockLlmHandler();
        llm.Script("openai.chat", Text("c1", "hi"));
        var client = Tracked(llm);
        var messages = new List<ChatMessage>
        {
            new(ChatRole.User, "hi"),
            new(ChatRole.Tool, [new FunctionResultContent("call_1", new { name = "x", image = new byte[] { 1, 2, 3, 4, 5, 6 } })]),
        };

        await RudderStackAI.RunInteractionAsync(new() { UserId = "u" }, _ => client.GetResponseAsync(messages, cancellationToken: Ct));
        await RudderStackAI.FlushAsync(ct: Ct);

        var sent = Assert.Single(recorder.Named("ai_llm_response_received"))["input_messages"]!.ToJsonString();
        Assert.Contains("\"name\"", sent);
        Assert.DoesNotContain(Convert.ToBase64String(new byte[] { 1, 2, 3, 4, 5, 6 }), sent);
    }

    [Fact]
    public async Task ChatClient_ModelOnInnerClient_RequestedModelIsTheDefault()
    {
        var recorder = Configure(o => o.EmitLlmCalls = true);
        var inner = new FakeChatClient(token => FakeChatClient.Updates(
            [new ChatResponseUpdate(ChatRole.Assistant, "hi") { ResponseId = "r1", ModelId = "routed-model", FinishReason = ChatFinishReason.Stop }], null, token));
        var client = inner.AsBuilder().UseRudderStack().Build();

        await RudderStackAI.RunInteractionAsync(new() { UserId = "u" }, async _ =>
        {
            await foreach (var unused in client.GetStreamingResponseAsync("hi", cancellationToken: Ct)) { }
        });

        await RudderStackAI.FlushAsync(ct: Ct);
        var call = Assert.Single(recorder.Named("ai_llm_response_received"));
        Assert.Equal("routed-model", (string?)call["model"]);
        Assert.Equal("gpt-4.1-mini", (string?)call["requested_model"]);
    }

    [Fact]
    public async Task ChatClientStream_SynchronousInitFailure_RecordsTheProviderError()
    {
        var recorder = Configure();
        var inner = new FakeChatClient(_ => throw new HttpRequestException("boom", null, System.Net.HttpStatusCode.TooManyRequests));
        var client = inner.AsBuilder().UseRudderStack().Build();

        await Assert.ThrowsAsync<HttpRequestException>(() => RudderStackAI.RunInteractionAsync(new() { UserId = "u" }, async _ =>
        {
            await foreach (var unused in client.GetStreamingResponseAsync("hi", cancellationToken: Ct)) { }
        }));

        Assert.Equal("rate_limit", (string?)recorder.Response()["error_type"]);
    }

    [Fact]
    public async Task ChatClientStream_DisposeThrows_StillRecordsAndPropagates()
    {
        var recorder = Configure();
        var inner = new FakeChatClient(_ => Throwing());
        var client = inner.AsBuilder().UseRudderStack().Build();

        await Assert.ThrowsAsync<HttpRequestException>(() => RudderStackAI.RunInteractionAsync(new() { UserId = "u" }, async _ =>
        {
            await foreach (var unused in client.GetStreamingResponseAsync("hi", cancellationToken: Ct)) { }
        }));

        var p = recorder.Response();
        Assert.Equal(1, (long)p["llm_call_count"]!);
        Assert.Equal("rate_limit", (string?)p["error_type"]);

        static IAsyncEnumerable<ChatResponseUpdate> Throwing() => new FailsOnDispose();
    }

    private sealed class FailsOnDispose : IAsyncEnumerable<ChatResponseUpdate>, IAsyncEnumerator<ChatResponseUpdate>
    {
        public ChatResponseUpdate Current => new(ChatRole.Assistant, "hi");

        public IAsyncEnumerator<ChatResponseUpdate> GetAsyncEnumerator(CancellationToken cancellationToken = default) => this;

        public ValueTask<bool> MoveNextAsync() => ValueTask.FromResult(false);

        public ValueTask DisposeAsync() => throw new HttpRequestException("close", null, System.Net.HttpStatusCode.TooManyRequests);
    }

    [Fact]
    public void CallState_WithoutContentCapture_KeepsNoStreamedText()
    {
        Configure();
        var (interaction, _) = RudderStackAI.InteractionForCall(null, "t");
        var state = new CallState(interaction, true, DateTimeOffset.UtcNow, null, new RudderStackChatClientOptions());
        state.Observe(new ChatResponseUpdate(ChatRole.Assistant, "a long answer") { ResponseId = "r1" });
        state.Observe(new ChatResponseUpdate(ChatRole.Assistant, [new UsageContent(new UsageDetails { InputTokenCount = 7 })]) { ResponseId = "r1" });

        var response = state.Aggregate();

        Assert.Equal("", response.Text);
        Assert.Equal(7, response.Usage?.InputTokenCount);
        interaction.End();
    }

    [Fact]
    public async Task CallState_CompetingFinalizer_WaitsForTheRecording()
    {
        Configure();
        var (interaction, _) = RudderStackAI.InteractionForCall(null, "t");
        var state = new CallState(interaction, true, DateTimeOffset.UtcNow, null, new RudderStackChatClientOptions());
        Assert.True(state.TryFinish());
        var waiter = Task.Run(state.AwaitRecorded, Ct);

        Assert.NotSame(waiter, await Task.WhenAny(waiter, Task.Delay(200, Ct)));
        state.Recorded();

        await waiter.WaitAsync(TimeSpan.FromSeconds(5), Ct);
        interaction.End();
    }
}
