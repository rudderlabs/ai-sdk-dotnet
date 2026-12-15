#pragma warning disable xUnit1051 // The helpers take their own optional token; cancellation is the subject of some tests.
using System.ClientModel;
using System.ClientModel.Primitives;
using System.Net.ServerSentEvents;
using System.Text.Json;
using System.Text.Json.Nodes;
using OpenAI;
using OpenAI.Chat;
using Xunit;
using static RudderStack.AI.OpenAI.Tests.Wire;

namespace RudderStack.AI.OpenAI.Tests;

public sealed class OpenAIWrapperTests : IDisposable
{
    private readonly Rig rig = new();

    public void Dispose() => rig.Dispose();

    // A tool-free call through the real client, inside an interaction.
    private static Task Interaction(Func<Interaction, Task> body) => RudderStackAI.RunInteractionAsync(new() { UserId = "u" }, body);

    private static async Task<ClientResult> Post(OpenAIClientOptions options, string route, string body, bool stream = false, CancellationToken token = default) =>
        await OpenAICallOps.SendPipelineAsync(options, route, BinaryContent.Create(BinaryData.FromString(body)), new RequestOptions { BufferResponse = !stream, CancellationToken = token });

    // A streamed chat request exactly as written, read to its end.
    private static async Task<List<string>> ReadStream(OpenAIClientOptions options, string body)
    {
        var events = new List<string>();
        using var response = (await Post(options, "chat/completions", body, stream: true)).GetRawResponse();
        await foreach (var item in SseParser.Create(response.ContentStream!).EnumerateAsync()) events.Add(item.Data);
        return events;
    }

    [Fact]
    public async Task OpenAIStream_EarlyBreak_RecordsCancelled()
    {
        rig.Script("openai.chat", ChatStream(hangAfter: true));
        await Interaction(async _ =>
        {
            await foreach (var _1 in rig.Chat().CompleteChatStreamingAsync(new UserChatMessage("hi"))) break;
        });

        var p = await rig.ResponseAsync();
        Assert.Equal("cancelled", (string?)p["response_status"]);
        Assert.Equal("cancelled", (string?)p["error_type"]);
        Assert.Equal(1, (long)p["llm_call_count"]!);
        Assert.Null(p["total_cost_usd"]);
    }

    [Theory]
    [InlineData("ttl_expired", true)]
    [InlineData("shutdown", false)]
    public async Task OpenAIStream_SdkEndsTheCallsOwnInteraction_KeepsEndReasonAndDisconnect(string endReason, bool disconnectDuringEnd)
    {
        var ct = TestContext.Current.CancellationToken;
        var clock = new ManualClock(DateTimeOffset.FromUnixTimeSeconds(1_700_000_000));
        RudderStackAI.Clock = clock;
        rig.Script("openai.chat", Sse([Chunk("Hi")], hangAfter: true));
        using var disconnect = new CancellationTokenSource();
        using var context = RudderStackAI.UseContext(new() { Disconnected = () => disconnect.IsCancellationRequested });
        if (disconnectDuringEnd)
        {
            RudderStackAI.Configure(o =>
            {
                o.CaptureContent = true;
                o.RedactHook = text =>
                {
                    if (text.Contains("Hi", StringComparison.Ordinal)) disconnect.Cancel();
                    return text;
                };
            });
        }

        await using var stream = rig.Chat().CompleteChatStreamingAsync([new UserChatMessage("hi")], cancellationToken: ct).GetAsyncEnumerator(ct);
        Assert.True(await stream.MoveNextAsync());
        Assert.False(disconnect.IsCancellationRequested);
        if (endReason == "ttl_expired")
        {
            clock.Now += RudderStackAI.Options.Limits.Ttl + TimeSpan.FromMinutes(1);
            await Task.Run(() => InteractionRegistry.Sweep(force: true), ct).WaitAsync(TimeSpan.FromSeconds(10), ct);
            Assert.True(await RudderStackAI.FlushAsync(ct: ct));
        }
        else
        {
            Assert.True(await RudderStackAI.ShutdownAsync(ct: ct));
        }

        Assert.Equal(disconnectDuringEnd, disconnect.IsCancellationRequested);
        var ended = rig.Recorder.Response();
        Assert.Equal("incomplete", (string?)ended["response_status"]);
        Assert.Equal(endReason, (string?)ended["end_reason"]);
        Assert.Equal(disconnectDuringEnd ? true : null, (bool?)ended["client_disconnected"]);
        Assert.Equal(1, (long)ended["llm_call_count"]!);
        var call = Assert.Single(rig.Recorder.Named("ai_llm_response_received"));
        Assert.Equal("cancelled", (string?)call["error_type"]);
    }

    [Fact]
    public async Task OpenAIStream_ShutdownWaitsForFinalizationAlreadyInProgress()
    {
        var ct = TestContext.Current.CancellationToken;
        var bound = TimeSpan.FromSeconds(10);
        var clock = new ManualClock(DateTimeOffset.FromUnixTimeSeconds(1_700_000_000));
        RudderStackAI.Clock = clock;
        rig.Script("openai.chat", Sse([Chunk("Hi")], hangAfter: true));
        var (finalizing, release) = BlockStreamFinalization(bound, ct);

        await using var stream = rig.Chat().CompleteChatStreamingAsync([new UserChatMessage("hi")], cancellationToken: ct).GetAsyncEnumerator(ct);
        Assert.True(await stream.MoveNextAsync());
        clock.Now += RudderStackAI.Options.Limits.Ttl + TimeSpan.FromMinutes(1);
        var owner = Task.Run(() => InteractionRegistry.Sweep(force: true), ct);
        Task<bool> shutdown;
        try
        {
            await finalizing.Task.WaitAsync(bound, ct);
            Assert.False(await RudderStackAI.ShutdownAsync(TimeSpan.FromSeconds(1), ct).WaitAsync(bound, ct));
            shutdown = RudderStackAI.ShutdownAsync(ct: ct);
        }
        finally
        {
            release.TrySetResult();
            await owner.WaitAsync(bound, ct);
        }

        Assert.True(await shutdown.WaitAsync(bound, ct));
        Assert.Equal("ttl_expired", (string?)rig.Recorder.Response()["end_reason"]);
    }

    [Fact]
    public async Task OpenAIStream_TaskFlushWaitsForConcurrentEndWithinBudget()
    {
        var ct = TestContext.Current.CancellationToken;
        var bound = TimeSpan.FromSeconds(10);
        var clock = new ManualClock(DateTimeOffset.FromUnixTimeSeconds(1_700_000_000));
        RudderStackAI.Clock = clock;
        rig.Script("openai.chat", Sse([Chunk("Hi")], hangAfter: true));
        var reading = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finishTask = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var flushTimeout = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var (finalizing, release) = BlockStreamFinalization(bound, ct);
        RudderStackAI.Configure(o =>
        {
            o.OnError = (_, info) =>
            {
                if (info.Kind == ErrorKind.FlushTimeout && info.Where == "RunTaskAsync") flushTimeout.TrySetResult();
            };
        });

        var run = RudderStackAI.RunTaskAsync("job", new() { FlushTimeout = TimeSpan.FromSeconds(1) }, async _ =>
        {
            await using var stream = rig.Chat().CompleteChatStreamingAsync([new UserChatMessage("hi")], cancellationToken: ct).GetAsyncEnumerator(ct);
            Assert.True(await stream.MoveNextAsync());
            reading.SetResult();
            await finishTask.Task.WaitAsync(bound, ct);
        });
        var owner = Task.CompletedTask;
        try
        {
            await reading.Task.WaitAsync(bound, ct);
            clock.Now += RudderStackAI.Options.Limits.Ttl + TimeSpan.FromMinutes(1);
            owner = Task.Run(() => InteractionRegistry.Sweep(force: true), ct);
            await finalizing.Task.WaitAsync(bound, ct);
            finishTask.SetResult();
            await run.WaitAsync(bound, ct);
            Assert.True(flushTimeout.Task.IsCompleted);
            Assert.Empty(rig.Recorder.Named("ai_response_received"));
        }
        finally
        {
            finishTask.TrySetResult();
            release.TrySetResult();
            await Task.WhenAll(owner, run).WaitAsync(bound, ct);
        }

        Assert.Equal("ttl_expired", (string?)rig.Recorder.Response()["end_reason"]);
    }

    private static (TaskCompletionSource Finalizing, TaskCompletionSource Release) BlockStreamFinalization(TimeSpan bound, CancellationToken ct)
    {
        var finalizing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        RudderStackAI.Configure(o =>
        {
            o.CaptureContent = true;
            o.RedactHook = text =>
            {
                if (text.Contains("Hi", StringComparison.Ordinal))
                {
                    finalizing.TrySetResult();
                    release.Task.WaitAsync(bound, ct).GetAwaiter().GetResult();
                }
                return text;
            };
        });
        return (finalizing, release);
    }

    private sealed class ManualClock(DateTimeOffset start) : TimeProvider
    {
        internal DateTimeOffset Now { get; set; } = start;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    [Fact]
    public async Task OpenAI_StreamOptionsRejected_ResendsWithout()
    {
        rig.Script("openai.chat", Error(400, "Unknown parameter: 'stream_options'", "unknown_parameter", "stream_options"), ChatStream());
        await Interaction(async _ => await ReadStream(rig.Options(), StreamRequest));

        Assert.Equal(2, rig.Llm.Requests.Count);
        Assert.Contains("include_usage", rig.Llm.Requests[0].Body, StringComparison.Ordinal);
        Assert.DoesNotContain("stream_options", rig.Llm.Requests[1].Body, StringComparison.Ordinal);
        var p = await rig.ResponseAsync();
        Assert.Equal(1, (long)p["llm_call_count"]!);
        Assert.Equal("success", (string?)p["response_status"]);
    }

    [Fact]
    public async Task OpenAI_RetryInsideSdk_CountedOnce()
    {
        rig.Script("openai.chat", Error(500, "boom"), Reply(ChatBody()));
        await Interaction(async _ => await rig.Chat(rig.Options(retry: new NoDelayRetry(2))).CompleteChatAsync(new UserChatMessage("hi")));

        Assert.Equal(2, rig.Llm.Requests.Count);
        var p = await rig.ResponseAsync();
        Assert.Equal(1, (long)p["llm_call_count"]!);
        Assert.Equal("success", (string?)p["response_status"]);
    }

    [Fact]
    public async Task OpenAI_RetriesExhausted_OneFailedCall()
    {
        rig.Script("openai.chat", Error(500, "a"), Error(500, "b"), Error(500, "c"));
        await Assert.ThrowsAsync<ClientResultException>(() => Interaction(async _ => await rig.Chat(rig.Options(retry: new NoDelayRetry(2))).CompleteChatAsync(new UserChatMessage("hi"))));

        Assert.Equal(3, rig.Llm.Requests.Count);
        var p = await rig.ResponseAsync();
        Assert.Equal(1, (long)p["llm_call_count"]!);
        Assert.Equal("error", (string?)p["response_status"]);
        Assert.Equal(1, (long)p["usage_breakdown"]![0]!["error_count"]!);
    }

    [Fact]
    public async Task OpenAI_CancelledWhileWaitingToRetry_RecordedCancelled()
    {
        rig.Script("openai.chat", Error(500, "a"), Reply(ChatBody()));
        using var cts = new CancellationTokenSource(150);
        var options = rig.Options(retry: new NoDelayRetry(2, TimeSpan.FromSeconds(30)));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Interaction(async _ => await Post(options, "chat/completions", Request, token: cts.Token)));

        var p = await rig.ResponseAsync();
        Assert.Equal(1, (long)p["llm_call_count"]!);
        Assert.Equal("cancelled", (string?)p["error_type"]);
        Assert.Single(rig.Llm.Requests);
    }

    [Fact]
    public async Task OpenAI_AddRudderStackTwice_CountedOnce()
    {
        rig.Script("openai.chat", Reply(ChatBody()));
        await Interaction(async _ => await rig.Chat(rig.Options(twice: true)).CompleteChatAsync(new UserChatMessage("hi")));

        Assert.Equal(1, (long)(await rig.ResponseAsync())["llm_call_count"]!);
    }

    [Fact]
    public async Task OpenAIStream_CreatedOutsideReadInside_BindsAtFirstRead()
    {
        rig.Script("openai.chat", ChatStream());
        // Created with no interaction active: nothing is sent or reported until the first read.
        var stream = rig.Chat().CompleteChatStreamingAsync(new UserChatMessage("hi"));
        Assert.Empty(rig.Llm.Requests);
        await Interaction(async _ => await ReadAsync(stream));

        var p = await rig.ResponseAsync();
        Assert.Equal(1, (long)p["llm_call_count"]!);
        Assert.Equal("u", (string?)rig.Recorder.Tracks[0]["userId"]);
    }

    [Fact]
    public async Task OpenAIStream_InteractionEndsFirst_RecordedCancelled()
    {
        rig.Script("openai.chat", Sse([Chunk("Hel")], hangAfter: true));
        var interaction = RudderStackAI.StartInteraction(new() { UserId = "u" });
        await using var updates = interaction.Bind(Enumerate(rig.Chat().CompleteChatStreamingAsync(new UserChatMessage("hi")))).GetAsyncEnumerator();
        Assert.True(await updates.MoveNextAsync());
        interaction.End();

        var p = await rig.ResponseAsync();
        Assert.Equal("cancelled", (string?)p["error_type"]);
        Assert.Equal(1, (long)p["llm_call_count"]!);
    }

    private static async IAsyncEnumerable<StreamingChatCompletionUpdate> Enumerate(AsyncCollectionResult<StreamingChatCompletionUpdate> stream)
    {
        await foreach (var update in stream) yield return update;
    }

    [Fact]
    public async Task OpenAIStream_DisposedAfterTerminalEvent_StaysCompleted()
    {
        var response = """{"id":"r1","model":"gpt-4.1-mini","status":"completed","output":[],"usage":{"input_tokens":10,"output_tokens":5}}""";
        rig.Script("openai.responses", Sse([$$"""{"type":"response.output_text.delta","delta":"hi"}""", $$"""{"type":"response.completed","response":{{response}}}"""], hangAfter: true));
        await Interaction(async _ =>
        {
            using var response = (await Post(rig.Options(), "responses", """{"model":"gpt-4.1-mini","input":"hi","stream":true}""", stream: true)).GetRawResponse();
            await foreach (var item in SseParser.Create(response.ContentStream!).EnumerateAsync(TestContext.Current.CancellationToken))
            {
                if (item.Data.Contains("response.completed", StringComparison.Ordinal)) break;
            }
        });

        var p = await rig.ResponseAsync();
        Assert.Equal("success", (string?)p["response_status"]);
        Assert.Equal(10, (long)p["total_input_tokens"]!);
    }

    [Fact]
    public async Task OpenAIChatStream_EndsWithoutDone_NotApiError()
    {
        rig.Script("openai.chat", Sse([Chunk("Hel"), Chunk("", "stop")]));
        await Interaction(async _ => await ReadAsync(rig.Chat().CompleteChatStreamingAsync(new UserChatMessage("hi"))));

        var p = await rig.ResponseAsync();
        Assert.Equal("success", (string?)p["response_status"]);
        Assert.Null(p["error_type"]);
    }

    [Fact]
    public async Task OpenAIStream_DeadlinePasses_FailedTimeout()
    {
        rig.Script("openai.chat", Sse([Chunk("Hel")], hangAfter: true));
        var options = rig.Options(timeout: TimeSpan.FromMilliseconds(300));
        await Assert.ThrowsAnyAsync<Exception>(() => Interaction(async _ => await ReadAsync(rig.Chat(options).CompleteChatStreamingAsync(new UserChatMessage("hi")))));

        var p = await rig.ResponseAsync();
        Assert.Equal("timeout", (string?)p["error_type"]);
        Assert.Equal(1, (long)p["llm_call_count"]!);
    }

    [Fact]
    public async Task OpenAI_InjectedUsageChunk_HiddenFromCaller()
    {
        rig.Script("openai.chat", ChatStream());
        List<string> events = [];
        await Interaction(async _ => events = await ReadStream(rig.Options(), StreamRequest));

        Assert.Equal(4, events.Count);
        Assert.DoesNotContain(events, e => e.Contains("\"usage\"", StringComparison.Ordinal));
        Assert.Contains("\"include_usage\":true", rig.Llm.Requests[0].Body, StringComparison.Ordinal);
        var p = await rig.ResponseAsync();
        Assert.Equal(10, (long)p["total_input_tokens"]!);
        Assert.Equal(5, (long)p["total_output_tokens"]!);
    }

    [Fact]
    public async Task OpenAI_CallerSetIncludeUsage_ChunkKept()
    {
        rig.Script("openai.chat", ChatStream());
        var body = """{"model":"gpt-4.1-mini","messages":[],"stream":true,"stream_options":{"include_usage":true}}""";
        var events = new List<string>();
        await Interaction(async _ =>
        {
            using var response = (await Post(rig.Options(), "chat/completions", body, stream: true)).GetRawResponse();
            await foreach (var item in SseParser.Create(response.ContentStream!).EnumerateAsync(TestContext.Current.CancellationToken)) events.Add(item.Data);
        });

        Assert.Equal(body, rig.Llm.Requests[0].Body);
        Assert.Contains(events, e => e.Contains("\"usage\"", StringComparison.Ordinal));
        Assert.Equal(5, events.Count);
    }

    [Fact]
    public async Task OpenAI_StreamUsageTrue_NoResend()
    {
        rig.Script("openai.chat", Error(400, "Unknown parameter: 'stream_options'", "unknown_parameter", "stream_options"), ChatStream());
        var options = rig.Options(new RudderStackOpenAIOptions(StreamUsage: true));
        await Assert.ThrowsAsync<ClientResultException>(() => Interaction(async _ => await ReadStream(options, StreamRequest)));

        var request = Assert.Single(rig.Llm.Requests);
        Assert.Contains("include_usage", request.Body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task OpenAI_StreamUsageFalse_NeverInjected()
    {
        rig.Script("openai.chat", Sse([Chunk("hi", "stop"), "[DONE]"]));
        var options = rig.Options(new RudderStackOpenAIOptions(StreamUsage: false));
        await Interaction(async _ =>
        {
            using var response = (await Post(options, "chat/completions", StreamRequest, stream: true)).GetRawResponse();
            await new StreamReader(response.ContentStream!).ReadToEndAsync(TestContext.Current.CancellationToken);
        });

        Assert.Equal(StreamRequest, rig.Llm.Requests[0].Body);
        // Usage stays unknown: unpriced, with no placeholder tokens.
        var p = await rig.ResponseAsync();
        Assert.Equal("success", (string?)p["response_status"]);
    }

    [Theory]
    [InlineData("content_filter")]
    [InlineData("context_length_exceeded")]
    public async Task OpenAI_StreamOptionsRejectedForOtherReason_NotResent(string code)
    {
        rig.Script("openai.chat", Error(400, "rejected", code), ChatStream());
        await Assert.ThrowsAsync<ClientResultException>(() => Interaction(async _ => await ReadStream(rig.Options(), StreamRequest)));

        Assert.Single(rig.Llm.Requests);
        Assert.Equal(1, (long)(await rig.ResponseAsync())["llm_call_count"]!);
    }

    [Fact]
    public async Task OpenAI_HostNamedParameter_NotInjectedAgain()
    {
        rig.Script("openai.chat", Error(400, "Unknown parameter: 'stream_options'", "unknown_parameter", "stream_options"), ChatStream(), ChatStream());
        var options = rig.Options();
        await Interaction(async _ => await ReadStream(options, StreamRequest));
        await Interaction(async _ => await ReadStream(options, StreamRequest));

        Assert.Equal(3, rig.Llm.Requests.Count);
        Assert.Contains("include_usage", rig.Llm.Requests[0].Body, StringComparison.Ordinal);
        Assert.DoesNotContain("stream_options", rig.Llm.Requests[1].Body, StringComparison.Ordinal);
        Assert.DoesNotContain("stream_options", rig.Llm.Requests[2].Body, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("""{"zzz":1,"model":"m","messages":[],"stream":true,"big":12345678901234567890123,"num":1.0e+2,"esc":"é\n","n":null}""")]
    [InlineData("""{"model":"m","stream":true,"stream_options":{}}""")]
    [InlineData("""{"model":"m","stream":true,"stream_options":{"include_obfuscation":false}}""")]
    [InlineData("""{"model":"m","stream":true,"stream_options":{"include_usage":false,"x":1}}""")]
    [InlineData("""{"model":"m","stream":true,"stream_options":null}""")]
    [InlineData("{ \"model\" : \"m\",\n  \"stream\" : true }")]
    public async Task OpenAIPolicy_RequestBody_ByteIdenticalExceptStreamOptions(string body)
    {
        rig.Script("openai.chat", ChatStream());
        using var response = (await Post(rig.Options(), "chat/completions", body, stream: true)).GetRawResponse();
        await new StreamReader(response.ContentStream!).ReadToEndAsync(TestContext.Current.CancellationToken);

        var sent = rig.Llm.Requests[0].Body;
        // Removing the injected value leaves the app's bytes: the same text with the stream_options change undone.
        using var original = JsonDocument.Parse(body);
        using var received = JsonDocument.Parse(sent);
        Assert.True(received.RootElement.GetProperty("stream_options").GetProperty("include_usage").GetBoolean());
        foreach (var p in original.RootElement.EnumerateObject().Where(p => p.Name != "stream_options"))
        {
            Assert.Equal(p.Value.GetRawText(), received.RootElement.GetProperty(p.Name).GetRawText());
        }
        if (!body.Contains("stream_options", StringComparison.Ordinal))
        {
            // Nothing before the injected member changed.
            Assert.StartsWith(body[..body.LastIndexOf('}')].TrimEnd(), sent, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task OpenAIPolicy_NonChatPaths_PassThroughUntouched()
    {
        var options = rig.Options();
        var embeddings = """{"model":"e","input":"hello","zzz":1}""";
        Assert.Throws<ClientResultException>(() => PostSync(options, "embeddings", embeddings));
        await Assert.ThrowsAsync<ClientResultException>(async () => await Post(options, "embeddings", embeddings));
        await Assert.ThrowsAsync<ClientResultException>(async () => await Post(options, "models", "{}"));

        Assert.All(rig.Llm.Requests, r => Assert.Contains(r.Body, new[] { embeddings, "{}" }));
        await RudderStackAI.FlushAsync();
        Assert.Empty(rig.Recorder.Tracks);
    }

    private static void PostSync(OpenAIClientOptions options, string route, string body) =>
        OpenAICallOps.SendPipelineAsync(options, route, BinaryContent.Create(BinaryData.FromString(body)), new RequestOptions()).GetAwaiter().GetResult();

    [Fact]
    public async Task OpenAIPolicy_BufferedResponse_AppReadsBodyOnce()
    {
        var body = ChatBody();
        rig.Script("openai.chat", Reply(body));
        // Unbuffered by the transport: the policy buffers for itself, and the app still reads the stream from its start.
        using var response = (await Post(rig.Options(), "chat/completions", Request, stream: true)).GetRawResponse();
        var text = await new StreamReader(response.ContentStream!).ReadToEndAsync(TestContext.Current.CancellationToken);

        using var sent = JsonDocument.Parse(text);
        using var expected = JsonDocument.Parse(body);
        Assert.Equal(expected.RootElement.GetRawText(), sent.RootElement.GetRawText());
        Assert.Equal(1, (long)(await rig.ResponseAsync())["llm_call_count"]!);
    }

    [Fact]
    public async Task OpenAIPolicy_ProviderErrorBody_ReachesAppUnchanged()
    {
        rig.Script("openai.chat", Error(429, "Rate limit reached", "rate_limit_exceeded"));
        var error = await Assert.ThrowsAsync<ClientResultException>(() => Post(rig.Options(), "chat/completions", Request));

        Assert.Equal(429, error.Status);
        Assert.Contains("Rate limit reached", error.GetRawResponse()!.Content.ToString(), StringComparison.Ordinal);
        Assert.Contains("429", error.Message, StringComparison.Ordinal);
        var p = await rig.ResponseAsync();
        Assert.Equal("rate_limit", (string?)p["error_type"]);
    }

    [Fact]
    public async Task OpenAIChat_ServiceTierPriority_IsFast()
    {
        rig.Script("openai.chat", Reply(ChatBody(extra: ",\"service_tier\":\"priority\"")));
        await rig.Chat().CompleteChatAsync(new UserChatMessage("hi"));

        var call = Assert.Single(await rig.EventsAsync("ai_llm_response_received"));
        Assert.Equal("fast", (string?)call["service_tier"]);
    }

    [Fact]
    public async Task OpenAI_ToolCallsAndResults_CountedAndMatchedById()
    {
        rig.Script(
            "openai.chat",
            Reply("""{"id":"c1","model":"gpt-4.1-mini","choices":[{"index":0,"message":{"role":"assistant","content":null,"tool_calls":[{"id":"call_1","type":"function","function":{"name":"lookup","arguments":"{\"q\":1}"}}]},"finish_reason":"tool_calls"}],"usage":{"prompt_tokens":10,"completion_tokens":5}}"""),
            Reply(ChatBody("done")));
        await RudderStackAI.RunInteractionAsync(
            new() { UserId = "u", ToolBreakdown = true },
            async _ =>
            {
                await Post(rig.Options(), "chat/completions", Request);
                await Post(rig.Options(), "chat/completions", """{"model":"m","messages":[{"role":"tool","tool_call_id":"call_1","content":"{\"successful\":false}"}]}""");
            });

        var p = await rig.ResponseAsync();
        Assert.Equal(1, (long)p["tool_call_count"]!);
        var tool = p["tool_breakdown"]![0]!;
        Assert.Equal("lookup", (string?)tool["tool_name"]);
        Assert.Equal(1, (long)tool["error_count"]!);
    }

    // The non-streamed paths; streams are covered by the conformance fixture's per_call_content_openai_*_stream_* cases.
    [Theory]
    [InlineData("chat/completions", "openai.chat", Request,
        """{"id":"c1","model":"gpt-4.1-mini","choices":[{"index":0,"message":{"role":"assistant","content":null,"tool_calls":[{"id":"call_1","type":"function","function":{"name":"lookup","arguments":"{\"q\":1}"}}]},"finish_reason":"tool_calls"}],"usage":{"prompt_tokens":10,"completion_tokens":5}}""")]
    [InlineData("responses", "openai.responses", """{"model":"gpt-4.1-mini","input":"hi"}""",
        """{"id":"r1","model":"gpt-4.1-mini","status":"completed","output":[{"type":"function_call","id":"fc_1","call_id":"call_1","name":"lookup","arguments":"{\"q\":1}"}],"usage":{"input_tokens":10,"output_tokens":5}}""")]
    public async Task OpenAI_OutputToolCall_CarriesItsCallId(string path, string route, string request, string reply)
    {
        RudderStackAI.Configure(o => o.CaptureContent = true);
        rig.Script(route, Reply(reply));
        await Interaction(async _ => await Post(rig.Options(), path, request));

        var call = Assert.Single(await rig.EventsAsync("ai_llm_response_received"));
        Assert.Equal("""[{"id":"call_1","name":"lookup","arguments":{"q":1}}]""", call["output_tool_calls"]!.ToJsonString());
    }

    [Fact]
    public async Task OpenAI_FailedToolOutput_DeclaredEventCarriesApiError()
    {
        RudderStackAI.Configure(o => o.EventRules = new Dictionary<string, ToolEventRule> { ["lookup"] = "looked_up" });
        rig.Script(
            "openai.chat",
            Reply("""{"id":"c1","model":"gpt-4.1-mini","choices":[{"index":0,"message":{"role":"assistant","content":null,"tool_calls":[{"id":"call_1","type":"function","function":{"name":"lookup","arguments":"{}"}}]},"finish_reason":"tool_calls"}],"usage":{"prompt_tokens":10,"completion_tokens":5}}"""),
            Reply(ChatBody("done")));
        await Interaction(async _ =>
        {
            await Post(rig.Options(), "chat/completions", Request);
            await Post(rig.Options(), "chat/completions", """{"model":"m","messages":[{"role":"tool","tool_call_id":"call_1","content":"{\"successful\":false,\"error\":\"down\"}"}]}""");
        });

        var declared = Assert.Single(await rig.EventsAsync("looked_up"));
        Assert.Equal("error", (string?)declared["tool_status"]);
        Assert.Equal("api_error", (string?)declared["error_type"]);
    }

    [Fact]
    public async Task OpenAIPolicy_BackgroundResponse_NotTracked()
    {
        rig.Script("openai.responses", Reply("""{"id":"r1","model":"gpt-4.1-mini","status":"queued","output":[]}"""));
        await Post(rig.Options(), "responses", """{"model":"gpt-4.1-mini","input":"hi","background":true}""");

        await RudderStackAI.FlushAsync();
        Assert.Empty(rig.Recorder.Tracks);
    }

    private const string StructuredFixture = "structured-output-v0.1.json";

    public static TheoryData<string, bool> StructuredCases()
    {
        var data = new TheoryData<string, bool>();
        foreach (var c in TestKit.FixtureLoader.Load(StructuredFixture).Cases.Where(c => c.Json.TryGetProperty("provider", out var p) && p.GetString()!.StartsWith("openai", StringComparison.Ordinal)))
        {
            data.Add(c.Name, false);
            if (c.Json.TryGetProperty("provider_stream", out _)) data.Add(c.Name, true);
        }
        return data;
    }

    // The fixture's provider responses replayed through the policy: a forced tool the model called and nobody answered
    // is not counted, and a native response_format never makes one.
    [Theory]
    [MemberData(nameof(StructuredCases))]
    public async Task StructuredOutput_ProviderResponses_ThroughPolicy(string name, bool streamed)
    {
        var c = TestKit.FixtureLoader.Load(StructuredFixture).Cases.Single(x => x.Name == name).Json;
        var chat = c.GetProperty("provider").GetString() == "openai-chat";
        RudderStackAI.Configure(o =>
        {
            o.ToolBreakdown = true;
            o.EventRules = new Dictionary<string, ToolEventRule> { ["Schema"] = "schema_returned", ["lookup"] = "looked_up" };
        });
        var request = JsonNode.Parse(c.GetProperty("request").GetRawText())!.AsObject();
        request["model"] = "gpt-4o";
        request[chat ? "messages" : "input"] = chat ? JsonNode.Parse("""[{"role":"user","content":"hi"}]""") : JsonValue.Create("hi");
        if (streamed) request["stream"] = true;
        var route = chat ? "openai.chat" : "openai.responses";
        rig.Script(route, streamed
            ? Sse([.. c.GetProperty("provider_stream").EnumerateArray().Select(e => e.GetRawText()), .. chat ? ["[DONE]"] : Array.Empty<string>()])
            : Reply(c.GetProperty("provider_response").GetRawText()));

        await Interaction(async _ =>
        {
            using var response = (await Post(rig.Options(), chat ? "chat/completions" : "responses", request.ToJsonString(), stream: streamed)).GetRawResponse();
            if (streamed) await new StreamReader(response.ContentStream!).ReadToEndAsync();
        });

        var expected = c.GetProperty("expected");
        var p = await rig.ResponseAsync();
        Assert.Equal(expected.GetProperty("tool_call_count").GetInt64(), (long)p["tool_call_count"]!);
        Assert.Equal(expected.GetProperty("tool_events").GetInt32(), rig.Recorder.Named("schema_returned").Count + rig.Recorder.Named("looked_up").Count);
    }

    private sealed class NoDelayRetry(int maxRetries, TimeSpan? delay = null) : ClientRetryPolicy(maxRetries)
    {
        protected override TimeSpan GetNextDelay(PipelineMessage message, int tryCount) => delay ?? TimeSpan.Zero;
    }
}
