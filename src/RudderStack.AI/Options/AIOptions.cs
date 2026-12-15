extern alias Rudder;

using Rudder::RudderStack;

namespace RudderStack.AI;

/// <summary>
/// Process-wide settings, changed with <see cref="RudderStackAI.Configure(Action{AIOptions})"/>: the callback gets a
/// copy of the current settings, so only the properties it sets change.
/// </summary>
public sealed class AIOptions
{
    internal AIOptions()
    {
    }

    /// <summary>
    /// Your RudderStack client, used when no interaction, context or integration names one. <see langword="null"/> (the
    /// default) sends nothing.
    /// </summary>
    public IRudderAnalyticsClient? Analytics { get; set; }

    /// <summary>
    /// Which agent and user text to send: <see langword="true"/> for every kind, or per kind with a
    /// <see cref="CaptureContentPolicy"/>. Off by default: treat it as personal data. Masking and length caps always apply.
    /// </summary>
    public CaptureContentPolicy CaptureContent { get; set; } = CaptureContentPolicy.None;

    /// <summary>Also emit one <c>ai_llm_response_received</c> per model call. Off by default.</summary>
    public bool EmitLlmCalls { get; set; }

    /// <summary>Emit wrapper chat spans and manual spans. Off by default; independent of <see cref="EmitLlmCalls"/>.</summary>
    public bool EmitSpans { get; set; }

    /// <summary>Also emit <c>ai_task_started</c> when a task starts (not when it resumes). Off by default.</summary>
    public bool EmitTaskStarted { get; set; }

    /// <summary>
    /// Add <c>tool_breakdown</c> (calls, failures and durations per agent, MCP server, tool and parent tool) to
    /// <c>ai_response_received</c>. Tool names only, never inputs or outputs. Off by default.
    /// </summary>
    public bool ToolBreakdown { get; set; }

    /// <summary>
    /// Read identity from the RudderStack JavaScript SDK cookies (<c>rl_anonymous_id</c>, <c>rl_user_id</c>,
    /// <c>rl_session</c>) of a request. On by default; an interaction's own setting overrides it.
    /// </summary>
    public bool IdentityFromCookies { get; set; } = true;

    /// <summary>Use the SDK's default list prices when no cost was reported and no registered price matches. On by default.</summary>
    public bool DefaultPrices { get; set; } = true;

    /// <summary>Use a matching registered price over a reported cost when usage is known. Off by default.</summary>
    public bool PreferRegisteredPrices { get; set; }

    /// <summary>
    /// Mask emails, phone numbers, payment cards, IP addresses, API keys and tokens, US Social Security numbers and IBANs
    /// in the opt-in text fields. On by default; <see langword="false"/> sends text unmasked. Names and addresses are not caught.
    /// </summary>
    public bool Redact { get; set; } = true;

    /// <summary>
    /// Your own masking, run after the built-in one while <see cref="Redact"/> is on. If it throws or returns
    /// <see langword="null"/>, the field is dropped.
    /// </summary>
    public Func<string, string>? RedactHook { get; set; }

    /// <summary>
    /// Declared tool events, by tool name: each call of a listed tool sends one track event with the rule's name plus
    /// <c>tool_name</c>, <c>tool_call_id</c>, <c>tool_status</c>, <c>tool_duration_ms</c> and the interaction's IDs.
    /// Event names starting with <c>ai_</c> or <c>mcp_</c> are reserved.
    /// </summary>
    public IReadOnlyDictionary<string, ToolEventRule>? EventRules { get; set; }

    /// <summary>Intent classification of each answer, sent as <c>ai_interaction_classified</c>. Off when <see langword="null"/>.</summary>
    public ClassifierOptions? Classifier { get; set; }

    /// <summary>Scores each successful answer, sent as <c>ai_interaction_scored</c>. Off when <see langword="null"/>.</summary>
    public EvaluatorOptions? Evaluator { get; set; }

    /// <summary>
    /// Prices each successful model call in your own credits. After three unstable attempts the credits are omitted and
    /// <see cref="ErrorKind.CreditsUnstable"/> is reported. Off when <see langword="null"/>.
    /// </summary>
    public CreditsFunc? Credits { get; set; }

    /// <summary>
    /// Azure OpenAI deployment name to base model, used only to price calls with provider <c>azure.ai.openai</c>; events
    /// keep the deployment name. Names and models are compared lower-cased.
    /// </summary>
    public IReadOnlyDictionary<string, string>? AzureDeploymentModels { get; set; }

    /// <summary>
    /// Send <c>ai_user_action</c> from <c>TrackAction</c>. On by default; turn it off when the browser sends its own copy.
    /// </summary>
    public bool ServerFeedback { get; set; } = true;

    /// <summary>
    /// Told about every failure the SDK contained (it never throws into your code): the exception and what failed. At most
    /// one call per <see cref="ErrorKind"/> per minute; an exception it throws is ignored. Without it, the SDK writes one
    /// warning per kind, naming the exception's type only.
    /// </summary>
    public Action<Exception, ErrorInfo>? OnError { get; set; }

    /// <summary>
    /// On by default: when the process exits with events sent since the last flush, flush for at most 2 s.
    /// </summary>
    public bool FlushOnExit { get; set; } = true;

    /// <summary>
    /// Share of each event to send, by event name, from 0 to 1. The draw is keyed on <c>interaction_id</c>, so the sampled
    /// events of one interaction are kept or dropped together; kept events carry <c>sample_rate</c>. Events not listed are
    /// all sent: leave <c>ai_response_received</c> out, as cost totals need every answer.
    /// </summary>
    public IReadOnlyDictionary<string, double>? SampleRates { get; set; }

    /// <summary>
    /// Model prices by model name, each for its <see cref="ModelPrice.Provider"/> or any provider, merged into the
    /// registered prices on configure. A matching registered price overrides the SDK's default list price.
    /// </summary>
    public IReadOnlyDictionary<string, ModelPrice>? Prices { get; set; }

    /// <summary>Memory caps; <see langword="null"/> restores the defaults. Hitting one reports <see cref="ErrorKind.LimitReached"/>.</summary>
    public Limits Limits { get; set; } = new();

    internal AIOptions Clone() => (AIOptions)MemberwiseClone();
}
