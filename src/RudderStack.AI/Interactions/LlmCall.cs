namespace RudderStack.AI;

/// <summary>
/// One model call (or <see cref="CallCount"/> aggregated calls) for <see cref="Interaction.RecordCall"/>. Negative token
/// counts count as 0; reasoning tokens never exceed output tokens, which already hold them, unless output is 0 (unknown).
/// </summary>
public sealed record LlmCall
{
    /// <summary>The provider, for example <c>openai</c>; routers resolve to the served provider.</summary>
    public string? Provider { get; init; }

    /// <summary>The model that served the call.</summary>
    public string? Model { get; init; }

    /// <summary>The model the app asked for, when a router or gateway served another one.</summary>
    public string? RequestedModel { get; init; }

    /// <summary>Input tokens, cached and cache writes included.</summary>
    public long InputTokens { get; init; }

    /// <summary>Output tokens, reasoning included.</summary>
    public long OutputTokens { get; init; }

    /// <summary>Reasoning tokens; null when unknown (a reported 0 is kept).</summary>
    public long? ReasoningTokens { get; init; }

    /// <summary>Input tokens read from the provider's cache.</summary>
    public long CachedInputTokens { get; init; }

    /// <summary>Input tokens written to the provider's cache.</summary>
    public long CacheWriteTokens { get; init; }

    /// <summary>Of <see cref="CacheWriteTokens"/>, those written with a 1-hour lifetime.</summary>
    public long CacheWrite1hTokens { get; init; }

    /// <summary>The provider's service tier, normalised per provider.</summary>
    public string? ServiceTier { get; init; }

    /// <summary>Provider-run tool calls by kind (<c>web_search</c>, ...), priced when every kind has a fee.</summary>
    public IReadOnlyDictionary<string, int>? ServerToolCalls { get; init; }

    /// <summary>A cost the provider or framework reported in USD; wins unless the registered-price override applies. Negative or not finite is ignored.</summary>
    public double? CostUsd { get; init; }

    /// <summary>Credits the provider reported; without them the configured <see cref="AIOptions.Credits"/> hook prices successful calls.</summary>
    public double? Credits { get; init; }

    /// <summary>How many calls this report stands for (at least 1).</summary>
    public int CallCount { get; init; } = 1;

    /// <summary>How many of them failed; defaults to <see cref="CallCount"/> when <see cref="ErrorType"/> is set, else 0.</summary>
    public int? ErrorCount { get; init; }

    /// <summary>The agent that made the call.</summary>
    public string? AgentName { get; init; }

    /// <summary>The provider's response ID: a second report of the same ID is not counted again.</summary>
    public string? ResponseId { get; init; }

    /// <summary>Why the model stopped (<c>stop</c>, <c>length</c>, <c>content_filter</c>, ...).</summary>
    public string? FinishReason { get; init; }

    /// <summary>The call's classified failure (<c>rate_limit</c>, <c>timeout</c>, ...); null for a success.</summary>
    public string? ErrorType { get; init; }

    /// <summary>Usage was not reported: the call stays unpriced, never a placeholder 0.</summary>
    public bool UsageUnknown { get; init; }

    /// <summary>What the call was for (<c>chat</c>, <c>summarize</c>, ...).</summary>
    public string? CallPurpose { get; init; }

    /// <summary>A fallback model served the call.</summary>
    public bool? FallbackUsed { get; init; }

    /// <summary>The call ran on the customer's own provider key.</summary>
    public bool? Byok { get; init; }

    /// <summary>When the call started; with <see cref="EndedAt"/>, sets <c>latency_ms</c>.</summary>
    public DateTimeOffset? StartedAt { get; init; }

    /// <summary>When the call ended; now when unset.</summary>
    public DateTimeOffset? EndedAt { get; init; }

    /// <summary>
    /// When the first streamed output arrived; sets the call's <c>time_to_first_token_ms</c>. With
    /// <see cref="StartedAt"/> set and the token within the call, a successful call's also marks the
    /// answer's first token (earliest wins).
    /// </summary>
    public DateTimeOffset? FirstTokenAt { get; init; }

    /// <summary>The request's messages (GenAI <c>{ role, parts }</c>), sent on the call event with content capture on.</summary>
    public object? InputMessages { get; init; }

    /// <summary>The answer text, sent on the call event with content capture on.</summary>
    public string? OutputText { get; init; }

    /// <summary>The tool calls the model asked for (<c>{ id, name, arguments }</c>; <c>id</c> is the provider's tool-call ID), sent on the call event with content capture on.</summary>
    public object? OutputToolCalls { get; init; }

    // The request's messages as the provider sent them, for the classifier and evaluator (Node keepMessages); wins over
    // InputMessages there, which hold the GenAI shape.
    internal object? KeptMessages { get; init; }

    // The integration that reported it; a "tracing" one is a span report, deduplicated against a wrapper's twin.
    internal string? Integration { get; init; }

    // The span the call event joins (Task 13).
    internal string? SpanId { get; init; }

    // A span report's evidence for the nested-span rule.
    internal SpanSource? Span { get; init; }
}
