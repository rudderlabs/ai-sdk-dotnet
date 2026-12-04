#pragma warning disable xUnit1051 // The helpers take their own optional token.
using System.ClientModel;
using System.ClientModel.Primitives;
using Xunit;
using static RudderStack.AI.OpenAI.Tests.Wire;

namespace RudderStack.AI.OpenAI.Tests;

// Calls and stream filtering when the interaction ends before the call settles.
public sealed class OpenAIInteractionEndTests : IDisposable
{
    private readonly Rig rig = new();

    public void Dispose() => rig.Dispose();

    // Holds every request until released, so the app's handler can return while the request awaits headers.
    private sealed class Held(HttpMessageHandler inner, Task gate) : DelegatingHandler(inner)
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            await gate.ConfigureAwait(false);
            return await base.SendAsync(request, cancellationToken).ConfigureAwait(false);
        }
    }

    [Fact]
    public async Task OpenAIStream_DelayedHttpError_AfterTheHandlerReturned_IsInTheAnswer()
    {
        rig.Script("openai.chat", Error(401, "bad key", "invalid_api_key"));
        var gate = new TaskCompletionSource();
        var options = rig.Options();
        options.Transport = new HttpClientPipelineTransport(new HttpClient(new Held(rig.Llm, gate.Task), disposeHandler: false));
        Task? pending = null;
        await RudderStackAI.RunInteractionAsync(new() { UserId = "u" }, _ =>
        {
            pending = OpenAICallOps.SendPipelineAsync(options, "chat/completions", Body(StreamRequest), new RequestOptions());
            return Task.CompletedTask;
        });
        gate.SetResult();
        await Assert.ThrowsAsync<ClientResultException>(() => pending!);

        var answer = await rig.ResponseAsync();
        Assert.Equal(1, (long)answer["llm_call_count"]!);
        var call = Assert.Single(await rig.EventsAsync("ai_llm_response_received"));
        Assert.NotNull(call["error_type"]);
    }

    [Fact]
    public async Task OpenAIChatStream_EndMidStream_StillHidesTheInjectedUsageChunk()
    {
        rig.Script("openai.chat", ChatStream());
        var events = new List<string>();
        await RudderStackAI.RunInteractionAsync(new() { UserId = "u" }, async interaction =>
        {
            var result = await OpenAICallOps.SendPipelineAsync(rig.Options(), "chat/completions", Body(StreamRequest), new RequestOptions { BufferResponse = false });
            using var response = result.GetRawResponse();
            await foreach (var item in System.Net.ServerSentEvents.SseParser.Create(response.ContentStream!).EnumerateAsync())
            {
                events.Add(item.Data);
                // The app ends the interaction before it has read the whole stream.
                if (events.Count == 1) interaction.End();
            }
        });
        Assert.Contains("include_usage", rig.Llm.Requests[0].Body, StringComparison.Ordinal);
        Assert.Equal(4, events.Count);
        Assert.DoesNotContain(events, e => e.Contains("\"usage\"", StringComparison.Ordinal));
    }
}
