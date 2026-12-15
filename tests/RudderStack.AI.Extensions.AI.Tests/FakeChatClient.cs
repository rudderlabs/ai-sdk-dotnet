using System.Runtime.CompilerServices;
using Microsoft.Extensions.AI;

namespace RudderStack.AI.Extensions.AI.Tests;

/// <summary>An inner client that plays a script, for streams the mock server cannot break.</summary>
internal sealed class FakeChatClient(
    Func<CancellationToken, IAsyncEnumerable<ChatResponseUpdate>>? stream = null,
    Func<CancellationToken, Task<ChatResponse>>? response = null) : IChatClient
{
    public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
        response?.Invoke(cancellationToken) ?? throw new NotSupportedException();

    public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
        stream?.Invoke(cancellationToken) ?? throw new NotSupportedException();

    public object? GetService(Type serviceType, object? serviceKey = null) =>
        serviceType == typeof(ChatClientMetadata) ? new ChatClientMetadata("openai", null, "gpt-4.1-mini") : null;

    public void Dispose()
    {
    }

    internal static async IAsyncEnumerable<ChatResponseUpdate> Updates(IEnumerable<ChatResponseUpdate> items, Exception? thenThrow = null, [EnumeratorCancellation] CancellationToken token = default)
    {
        foreach (var item in items)
        {
            token.ThrowIfCancellationRequested();
            yield return item;
            await Task.Yield();
        }
        if (thenThrow is not null) throw thenThrow;
    }
}

/// <summary>An outer retry handler: a failed attempt is made once more.</summary>
internal sealed class RetryOnce(IChatClient inner) : DelegatingChatClient(inner)
{
    public override async Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
    {
        var list = messages.ToList();
        try
        {
            return await base.GetResponseAsync(list, options, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return await base.GetResponseAsync(list, options, cancellationToken);
        }
    }
}
