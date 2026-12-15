using System.Collections.Frozen;

namespace RudderStack.AI;

/// <summary>The spec's vocabularies and SDK-owned property names (Node <c>interaction.ts</c>, schema v0.4).</summary>
internal static class InteractionState
{
    internal const string UnknownTool = "unknown";

    internal static readonly FrozenSet<string> ResponseStatuses =
        FrozenSet.ToFrozenSet(["success", "error", "timeout", "cancelled", "paused", "incomplete", "blocked"], StringComparer.Ordinal);

    internal static readonly FrozenSet<string> PauseReasons =
        FrozenSet.ToFrozenSet(["approval", "human_input", "deferred_tool", "auth_required", "other"], StringComparer.Ordinal);

    internal static readonly FrozenSet<string> BlockReasons =
        FrozenSet.ToFrozenSet(["guardrail", "policy", "unsupported", "skipped", "other"], StringComparer.Ordinal);

    internal static readonly FrozenSet<string> Confidences = FrozenSet.ToFrozenSet(["low", "medium", "high"], StringComparer.Ordinal);

    internal static readonly FrozenSet<string> Surfaces = FrozenSet.ToFrozenSet(
        ["web", "mobile", "slack", "teams", "email", "chatgpt_app", "claude_app", "ide", "api", "other"], StringComparer.Ordinal);

    internal static readonly FrozenSet<string> AttachmentTypes = FrozenSet.ToFrozenSet(["image", "audio", "video", "pdf", "file"], StringComparer.Ordinal);

    /// <summary>A finish reason that did not finish the answer, and the error type it gives (an accepted cap gives none).</summary>
    internal static readonly FrozenDictionary<string, string> FinishErrors = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["length"] = "length",
        ["max_tokens"] = "length",
        ["content_filter"] = "content_filter",
    }.ToFrozenDictionary(StringComparer.Ordinal);

    /// <summary>Names custom properties can never set on <c>ai_response_received</c>.</summary>
    internal static readonly FrozenSet<string> Reserved = FrozenSet.ToFrozenSet(
        [
            "spec_version", "conversation_id", "interaction_id", "feature", "response_status", "trigger", "primary_model",
            "primary_provider", "latency_ms", "time_to_first_token_ms", "llm_call_count", "tool_call_count", "total_input_tokens",
            "total_output_tokens", "total_reasoning_tokens", "total_tokens", "total_cached_input_tokens", "total_cache_write_tokens",
            "total_cost_usd", "total_cost_source", "finish_reason", "error_type", "intent", "outcome", "usage_breakdown", "tool_breakdown",
            "response_text", "prompt_text", "input_method", "trace_id", "account_id", "on_behalf_of", "trigger_source", "task_name",
            "parent_interaction_id", "trigger_event_id", "source", "surface", "pause_reason", "client_disconnected", "end_reason",
            "pause_count", "total_paused_ms", "attachment_count", "attachment_types",
        ],
        StringComparer.Ordinal);

    /// <summary>Names a declared tool event's <see cref="ToolEventRule.Properties"/> can never set.</summary>
    internal static readonly FrozenSet<string> ToolEventReserved = FrozenSet.ToFrozenSet(
        [.. Reserved, "agent_name", "tool_name", "tool_call_id", "tool_status", "tool_duration_ms"], StringComparer.Ordinal);

    /// <summary>Null for an empty or null string.</summary>
    internal static string? NonEmpty(string? value) => string.IsNullOrEmpty(value) ? null : value;

    /// <summary>A reported amount as a <see langword="decimal"/>; null when it is out of range (a double past 7.9e28).</summary>
    internal static decimal? Money(double value) => Math.Abs(value) <= 7.9e28 ? (decimal)value : null;

    /// <summary>A count as Node's <c>count</c>: negative counts as 0.</summary>
    internal static long Count(long value) => value > 0 ? value : 0;
}
