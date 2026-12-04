using System.ClientModel;
using System.ClientModel.Primitives;
using System.Text.Json;
using RudderStack.AI.TestKit;
using Xunit;

namespace RudderStack.AI.OpenAI.Tests;

// The core classifier reads System.ClientModel's exception by reflection: this is where that package is available.
public sealed class ErrorClassifierTests
{
    [Fact]
    public async Task Classify_ClientResultException_ReadsStatusAndBody()
    {
        // The body code alone makes it a context-limit error: the message names none of the context phrases.
        var context = await Failed(400, """{ "error": { "message": "request rejected", "type": "invalid_request_error", "code": "context_length_exceeded" } }""");
        Assert.Equal("context_limit", ErrorClassifier.Classify(context).ErrorType);

        var limited = await Failed(429, """{ "error": { "message": "slow down", "code": "rate_limit_exceeded" } }""");
        Assert.Equal("rate_limit", ErrorClassifier.Classify(limited).ErrorType);

        var unknown = await Failed(500, """{ "error": { "message": "oops" } }""");
        Assert.Equal("api_error", ErrorClassifier.Classify(unknown).ErrorType);

        // No response: the provider SDK's error class is still provider evidence; the transport failure decides the type.
        var refused = new ClientResultException("failed", null, new HttpRequestException(HttpRequestError.ConnectionError, "refused"));
        Assert.Equal("connection_error", ErrorClassifier.Classify(refused).ErrorType);
        Assert.Equal("api_error", ErrorClassifier.Classify(new ClientResultException("failed")).ErrorType);
    }

    [Fact]
    public async Task Classify_ClientModelNetworkTimeout_IsTimeout()
    {
        using var handler = new MockLlmHandler();
        handler.Script("openai.chat", JsonDocument.Parse("""{"hang":true}""").RootElement);
        var options = OpenAICallOps.Options(handler, null, timeout: TimeSpan.FromMilliseconds(100));

        var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => OpenAICallOps.SendPipelineAsync(options, "chat/completions", BinaryContent.Create(BinaryData.FromString("{}")), new RequestOptions()));

        Assert.Equal("timeout", ErrorClassifier.Classify(error).ErrorType);
        Assert.Equal("cancelled", ErrorClassifier.Classify(new OperationCanceledException()).ErrorType);
    }

    // MockLlmHandler implements only SendAsync, so use the async pipeline.
    private static async Task<ClientResultException> Failed(int status, string body)
    {
        using var handler = new MockLlmHandler();
        handler.Script("openai.chat", JsonDocument.Parse($$"""{ "status": {{status}}, "json": {{body}} }""").RootElement);
        using var http = new HttpClient(handler, disposeHandler: false);
        var pipeline = ClientPipeline.Create(new ClientPipelineOptions
        {
            Transport = new HttpClientPipelineTransport(http),
            RetryPolicy = new ClientRetryPolicy(maxRetries: 0),
        });
        var message = pipeline.CreateMessage();
        message.Request.Method = "POST";
        message.Request.Uri = new Uri("https://llm.test/v1/chat/completions");
        message.Request.Content = BinaryContent.Create(BinaryData.FromString("{}"));
        await pipeline.SendAsync(message);
        return new ClientResultException(message.Response!);
    }
}
