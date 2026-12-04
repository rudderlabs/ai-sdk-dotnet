using Microsoft.Extensions.AI;

namespace RudderStack.AI.Extensions.AI;

/// <summary>Adds the RudderStack middleware to a <see cref="ChatClientBuilder"/>.</summary>
public static class RudderStackChatClientBuilderExtensions
{
    /// <summary>
    /// Reports every model call through the chat client: usage, model, finish reason, tool calls and errors, one
    /// <c>ai_response_received</c> per interaction. Add it after <c>UseFunctionInvocation()</c> so it sits next to the
    /// provider and sees every model call of the tool loop:
    /// <code>inner.AsBuilder().UseFunctionInvocation().UseRudderStack().Build()</code>
    /// Wrap a user turn in <see cref="RudderStackAI.RunInteractionAsync{T}"/> for one answer per turn; outside an
    /// interaction each call is its own answer.
    /// </summary>
    /// <param name="builder">The builder.</param>
    /// <param name="configure">Sets the <see cref="RudderStackChatClientOptions"/>.</param>
    /// <returns>The builder.</returns>
    public static ChatClientBuilder UseRudderStack(this ChatClientBuilder builder, Action<RudderStackChatClientOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(builder);
        return builder.Use(inner =>
        {
            var options = new RudderStackChatClientOptions();
            configure?.Invoke(options);
            return new RudderStackChatClient(inner, options);
        });
    }
}
