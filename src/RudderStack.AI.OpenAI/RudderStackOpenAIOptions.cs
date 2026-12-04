extern alias Rudder;

using Rudder::RudderStack;

namespace RudderStack.AI.OpenAI;

/// <summary>Options of <see cref="RudderStackOpenAIExtensions.AddRudderStack{TOptions}"/>.</summary>
/// <param name="Provider">
/// The <c>provider</c> sent with each call. Defaults to <c>openai</c>, or <c>azure.ai.openai</c> for a <c>*.openai.azure.com</c> host;
/// set it for OpenAI-compatible endpoints (<c>openrouter</c>, <c>litellm</c>, <c>vllm</c>, ...).
/// </param>
/// <param name="Analytics">The RudderStack client for calls made through this client when no interaction or context names one.</param>
/// <param name="CallPurpose">What the calls are for (<c>chat</c>, <c>summarize</c>, ...), sent as <c>call_purpose</c>.</param>
/// <param name="FallbackUsed">Whether the app selected a fallback model, sent as <c>fallback_used</c>.</param>
/// <param name="Byok">Whether the calls use the end customer's own provider key, sent as <c>byok</c>.</param>
/// <param name="StreamUsage">
/// Ask streamed Chat Completions for usage (<c>stream_options.include_usage</c>), so tokens and cost are known.
/// <c>null</c> (default) asks on every host and sends a rejected request (HTTP 400 or 422 naming the parameter, or with no
/// error code) once more without it; once a host names it, it is not asked there again. <c>true</c> always asks, with no
/// resend; <c>false</c> never asks (usage of a streamed call stays unknown, unpriced).
/// </param>
public sealed record RudderStackOpenAIOptions(
    string? Provider = null,
    IRudderAnalyticsClient? Analytics = null,
    string? CallPurpose = null,
    bool? FallbackUsed = null,
    bool? Byok = null,
    bool? StreamUsage = null);
