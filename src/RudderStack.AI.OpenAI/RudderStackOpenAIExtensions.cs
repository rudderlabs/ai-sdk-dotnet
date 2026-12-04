using System.ClientModel.Primitives;

namespace RudderStack.AI.OpenAI;

/// <summary>Tracks calls of the OpenAI .NET client (and clients built on <c>System.ClientModel</c> that speak its wire format).</summary>
public static class RudderStackOpenAIExtensions
{
    /// <summary>
    /// Adds the RudderStack policy to <paramref name="options"/>: each Chat Completions and Responses call (streamed or not)
    /// through a client built with them is reported as one model call, inside the current interaction or as its own answer;
    /// every other request passes through. Tracking never changes what the app sends or receives, except that a streamed
    /// Chat Completions request asks for usage (see <see cref="RudderStackOpenAIOptions.StreamUsage"/>) and the usage chunk
    /// that adds is hidden from the app. Applied twice, each call is still tracked once.
    /// </summary>
    /// <typeparam name="TOptions">The client options type (<c>OpenAIClientOptions</c>, <c>AzureOpenAIClientOptions</c>, ...).</typeparam>
    /// <param name="options">The options to add the policy to.</param>
    /// <param name="o">How calls are labelled; defaults to the <c>openai</c> provider.</param>
    /// <returns><paramref name="options"/>.</returns>
    /// <example>
    /// <code>
    /// var client = new ChatClient("gpt-4.1-mini", credential, new OpenAIClientOptions().AddRudderStack());
    /// </code>
    /// </example>
    public static TOptions AddRudderStack<TOptions>(this TOptions options, RudderStackOpenAIOptions? o = null)
        where TOptions : ClientPipelineOptions
    {
        ArgumentNullException.ThrowIfNull(options);
        // PerCall: one SDK method is one call, so a retry that succeeds is not counted.
        options.AddPolicy(new RudderStackOpenAIPolicy(o ?? new RudderStackOpenAIOptions()), PipelinePosition.PerCall);
        return options;
    }
}
