extern alias Rudder;

using Rudder::RudderStack;

namespace RudderStack.AI.Extensions.AI;

/// <summary>Options for <see cref="RudderStackChatClient"/>; every field is optional.</summary>
public sealed class RudderStackChatClientOptions
{
    /// <summary>
    /// The provider label, for example <c>openai</c>. Default: the inner client's <c>ChatClientMetadata.ProviderName</c>,
    /// normalised (<c>azure_openai</c> becomes <c>azure.ai.openai</c>).
    /// </summary>
    public string? Provider { get; set; }

    /// <summary>The RudderStack client for calls through this chat client when no interaction or context names one.</summary>
    public IRudderAnalyticsClient? Analytics { get; set; }

    /// <summary>What the calls are for (<c>chat</c>, <c>summarize</c>, ...), sent as <c>call_purpose</c>.</summary>
    public string? CallPurpose { get; set; }

    /// <summary>Whether a fallback model served the calls, sent as <c>fallback_used</c>.</summary>
    public bool? FallbackUsed { get; set; }

    /// <summary>Whether the calls ran on the customer's own provider key, sent as <c>byok</c>.</summary>
    public bool? Byok { get; set; }
}
