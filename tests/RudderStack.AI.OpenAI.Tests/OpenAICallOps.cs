using System.ClientModel;
using System.ClientModel.Primitives;
using System.Net.ServerSentEvents;
using System.Text.Json;
using OpenAI;
using OpenAI.Chat;
using RudderStack.AI.TestKit;

namespace RudderStack.AI.OpenAI.Tests;

// The `call` step op for the OpenAI routes (FIXTURE-FORMAT.md): the fixture's params go to the mock unchanged, through
// a client whose options carry the RudderStack policy.
internal static class OpenAICallOps
{
    private static readonly string[] Apis = ["openai.chat", "openai.responses"];

    internal static OpRegistry Registry()
    {
        var ops = CoreOps.Registry();
        Register(ops);
        return ops;
    }

    internal static void Register(OpRegistry ops) => ops.Register(
            "call",
            ["api", "params", "provider", "call_options", "wrap_twice", "consume", "abort_after_ms", "timeout_ms", "during", "stream_error", "request_id", "expect_error"],
            CallAsync,
            step => step.TryGetProperty("api", out var api) && Apis.Contains(api.GetString()) ? null : $"op call api {(step.TryGetProperty("api", out var a) ? a.GetString() : "?")} has no .NET handler");

    // The client options a case builds: the mock transport, no retries, the policy once (or twice).
    internal static OpenAIClientOptions Options(MockLlmHandler llm, RudderStackOpenAIOptions? tracking, bool twice = false, TimeSpan? timeout = null, ClientRetryPolicy? retry = null)
    {
        var options = new OpenAIClientOptions
        {
            Endpoint = new Uri("http://mock.test/v1"),
            RetryPolicy = retry ?? new ClientRetryPolicy(0),
            // The mock outlives the client: a case's later hang replies need it open.
            Transport = new HttpClientPipelineTransport(new HttpClient(llm, disposeHandler: false)),
            NetworkTimeout = timeout,
        };
        options.AddRudderStack(tracking);
        if (twice) options.AddRudderStack(tracking);
        return options;
    }

    private static async Task CallAsync(StepContext ctx, JsonElement step)
    {
        var parameters = step.GetProperty("params");
        var stream = parameters.TryGetProperty("stream", out var s) && s.ValueKind == JsonValueKind.True;
        var tracking = new RudderStackOpenAIOptions(
            Provider: Text(step, "provider"),
            CallPurpose: Text(step.TryGetProperty("call_options", out var co) ? co : default, "call_purpose"),
            FallbackUsed: Flag(step.TryGetProperty("call_options", out var fo) ? fo : default, "fallback_used"),
            Byok: Flag(step.TryGetProperty("call_options", out var bo) ? bo : default, "byok"));
        var timeout = step.TryGetProperty("timeout_ms", out var t) ? TimeSpan.FromMilliseconds(t.GetDouble()) : (TimeSpan?)null;
        var options = Options(ctx.Llm, tracking, step.TryGetProperty("wrap_twice", out var w) && w.ValueKind == JsonValueKind.True, timeout);
        using var abort = new CancellationTokenSource();
        if (step.TryGetProperty("abort_after_ms", out var after)) abort.CancelAfter(TimeSpan.FromMilliseconds(after.GetDouble()));
        var chat = step.GetProperty("api").GetString() == "openai.chat";
        var expectError = step.TryGetProperty("expect_error", out var e) && e.ValueKind == JsonValueKind.True;
        try
        {
            await SendAsync(ctx, step, options, chat, parameters, stream, abort.Token).ConfigureAwait(false);
        }
        catch (Exception) when (expectError || (stream && abort.IsCancellationRequested))
        {
            // The fixture expects the call to raise, or aborts a stream, which may end quietly or raise.
        }
        await CoreOps.SettleAsync(ctx).ConfigureAwait(false);
    }

    private static async Task SendAsync(StepContext ctx, JsonElement step, OpenAIClientOptions options, bool chat, JsonElement parameters, bool stream, CancellationToken token)
    {
        var body = BinaryContent.Create(BinaryData.FromString(parameters.GetRawText()));
        var requestOptions = new RequestOptions { CancellationToken = token, BufferResponse = !stream };
        ClientResult result;
        if (chat)
        {
            var model = parameters.TryGetProperty("model", out var m) ? m.GetString()! : "m";
            result = await new ChatClient(model, new ApiKeyCredential("k"), options).CompleteChatAsync(body, requestOptions).ConfigureAwait(false);
        }
        else
        {
            result = await SendPipelineAsync(options, "responses", body, requestOptions).ConfigureAwait(false);
        }
        var response = result.GetRawResponse();
        if (!stream)
        {
            _ = response.Content;
            return;
        }
        using (response)
        {
            await using var events = SseParser.Create(response.ContentStream!).EnumerateAsync(token).GetAsyncEnumerator(token);
            var first = true;
            while (await events.MoveNextAsync().ConfigureAwait(false))
            {
                if (events.Current.Data == "[DONE]") break;
                if (first && step.TryGetProperty("consume", out var consume) && consume.GetString() == "first_chunk") return;
                if (first && step.TryGetProperty("during", out var during))
                {
                    await ctx.RunStepsAsync(during).ConfigureAwait(false);
                }
                first = false;
            }
        }
    }

    // A call through the client pipeline, as a client without a protocol method sends it.
    internal static async Task<ClientResult> SendPipelineAsync(OpenAIClientOptions options, string route, BinaryContent body, RequestOptions requestOptions)
    {
        var pipeline = ClientPipeline.Create(options, [], [], []);
        var message = pipeline.CreateMessage();
        message.Request.Method = "POST";
        message.Request.Uri = new Uri(options.Endpoint!, $"{options.Endpoint!.AbsolutePath.TrimEnd('/')}/{route}");
        message.Request.Headers.Set("Content-Type", "application/json");
        message.Request.Content = body;
        message.Apply(requestOptions);
        await pipeline.SendAsync(message).ConfigureAwait(false);
        var response = message.ExtractResponse()!;
        if (response.IsError) throw await ClientResultException.CreateAsync(response).ConfigureAwait(false);
        return ClientResult.FromResponse(response);
    }

    private static string? Text(JsonElement o, string key) =>
        o.ValueKind == JsonValueKind.Object && o.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static bool? Flag(JsonElement o, string key) =>
        o.ValueKind == JsonValueKind.Object && o.TryGetProperty(key, out var v) && v.ValueKind is JsonValueKind.True or JsonValueKind.False ? v.GetBoolean() : null;
}
