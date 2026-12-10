using System.Collections.Frozen;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace RudderStack.AI;

/// <summary>
/// Which span attributes and events hold content, identical in every SDK (<c>span-content-keys-v0.1.json</c>), and how
/// the span content policy (<see cref="SpanCapture"/>) treats them (Node <c>tracing/content.ts</c>).
/// </summary>
internal static partial class SpanContentKeys
{
    internal static readonly string[] AttributeKeys =
    [
        "exception.message", "exception.stacktrace", "gen_ai.input.messages", "gen_ai.output.messages", "gen_ai.system_instructions",
        "gen_ai.tool.call.arguments", "gen_ai.tool.call.result", "gen_ai.retrieval.documents", "gen_ai.retrieval.query.text",
        "input.value", "output.value", "llm.prompt_template.template", "llm.prompt_template.variables", "reranker.query",
        "ai.response.text", "ai.response.object", "ai.response.reasoning", "ai.response.toolCalls", "ai.response.files",
        "ai.response.providerMetadata", "ai.toolCall.args", "ai.toolCall.result", "ai.request.text", "ai.value", "ai.values",
        "ai.embedding", "ai.embeddings", "ai.documents", "ai.ranking", "ai.decision.state", "ai.decision.questions",
        "ai.decision.answers", "traceloop.entity.input", "traceloop.entity.output", "pydantic_ai.all_messages",
        "all_messages_events", "final_result", "tool_arguments", "tool_response", "pydantic_ai.tool.deferral.metadata",
        "pydantic_ai.decision.state", "pydantic_ai.decision.questions", "pydantic_ai.decision.route_questions",
        "pydantic_ai.decision.answers", "model_request_parameters", "model_settings", "embedding_settings",
        "gen_ai.tool.definitions", "mirascope.response.messages", "mirascope.response.content", "mirascope.trace.arg_values",
        "mirascope.trace.output", "mirascope.annotation.reasoning", "ai.response.tool_calls",
    ];

    internal static readonly string[] AttributePrefixes =
    [
        "gen_ai.prompt", "gen_ai.completion", "llm.input_messages", "llm.output_messages", "llm.prompts", "retrieval.documents",
        "embedding.embeddings", "reranker.input_documents", "reranker.output_documents", "ai.prompt",
    ];

    /// <summary>Generic keys that are content only on spans of the named instrumentation scope.</summary>
    internal static readonly IReadOnlyDictionary<string, string[]> ScopedAttributeKeys = new Dictionary<string, string[]>(StringComparer.Ordinal)
    {
        ["pydantic-ai"] = ["prompt", "inputs"],
        ["mirascope.llm"] = ["error.message"],
        ["mirascope.ops"] = ["error.message"],
        ["eve.agent"] = ["agent.session.title", "agent.channel.delivery.input"],
    };

    internal static readonly string[] EventNames = ["gen_ai.choice", "gen_ai.client.inference.operation.details"];

    internal const string EventNamePattern = @"^gen_ai\..+\.message$";

    /// <summary>The content keys of the tool-calls kind; every other content key and content event is the messages kind.</summary>
    internal static readonly string[] ToolCallAttributeKeys =
        ["gen_ai.tool.call.arguments", "gen_ai.tool.call.result", "ai.toolCall.args", "ai.toolCall.result", "tool_arguments", "tool_response"];

    /// <summary>Never exported unless span http capture is on: the client's address, user agent and full URLs.</summary>
    internal static readonly string[] AlwaysStrippedKeys =
        ["client.address", "http.client_ip", "net.peer.ip", "network.peer.address", "user_agent.original", "http.user_agent", "url.full", "url.path", "url.query", "http.url", "http.target"];

    internal static readonly string[] AlwaysStrippedPrefixes = ["ai.request.headers.", "http.request.header.", "http.response.header."];

    /// <summary>The always-stripped keys span http capture keeps: <c>url.path</c> as is, the others without query and fragment.</summary>
    internal static readonly string[] HttpAttributeKeys = ["url.path", "url.full", "http.url", "http.target"];

    private static readonly FrozenSet<string> ContentSet = FrozenSet.ToFrozenSet(AttributeKeys, StringComparer.Ordinal);
    private static readonly FrozenSet<string> ToolCallSet = FrozenSet.ToFrozenSet(ToolCallAttributeKeys, StringComparer.Ordinal);
    private static readonly FrozenSet<string> StrippedSet = FrozenSet.ToFrozenSet(AlwaysStrippedKeys, StringComparer.Ordinal);
    private static readonly FrozenSet<string> HttpSet = FrozenSet.ToFrozenSet(HttpAttributeKeys, StringComparer.Ordinal);

    // Error text keeps the messages kind even on a tool span.
    private static readonly FrozenSet<string> ErrorKeys = FrozenSet.ToFrozenSet(["exception.message", "exception.stacktrace", "error.message"], StringComparer.Ordinal);

    internal static bool IsContentAttribute(string key, string? scope = null) =>
        ContentSet.Contains(key)
        || AttributePrefixes.Any(p => key.StartsWith(p, StringComparison.Ordinal))
        || (scope is not null && ScopedAttributeKeys.TryGetValue(scope, out var scoped) && scoped.Contains(key));

    internal static bool IsContentEvent(string name) => EventNames.Contains(name) || ContentEvent().IsMatch(name);

    internal static bool AlwaysStripped(string key) =>
        StrippedSet.Contains(key) || AlwaysStrippedPrefixes.Any(p => key.StartsWith(p, StringComparison.Ordinal));

    /// <summary>A tool-execution span: its message content is the tool's arguments and result.</summary>
    internal static bool IsToolSpan(IReadOnlyDictionary<string, JsonNode?> attributes) =>
        Is(attributes, "gen_ai.operation.name", "execute_tool") || Is(attributes, "openinference.span.kind", "TOOL")
        || Is(attributes, "traceloop.span.kind", "tool") || Is(attributes, "ai.operationId", "ai.toolCall")
        || Is(attributes, "langsmith.span.kind", "tool");

    /// <summary>Whether attribute <paramref name="key"/> is kept under <paramref name="kinds"/>, before masking.</summary>
    internal static bool Keeps(string key, SpanCapture kinds, bool toolSpan, string? scope = null)
    {
        if (AlwaysStripped(key)) return kinds.Http && HttpSet.Contains(key);
        if (!IsContentAttribute(key, scope)) return true;
        return ToolCallSet.Contains(key) || (toolSpan && !ErrorKeys.Contains(key)) ? kinds.ToolCalls : kinds.Messages;
    }

    /// <summary>
    /// The attributes <paramref name="kinds"/> keep: kept content is masked, unless <paramref name="masked"/> says it
    /// already was (error text is always masked); a string masking withholds drops the whole attribute.
    /// </summary>
    internal static Dictionary<string, JsonNode?> Capture(
        IEnumerable<KeyValuePair<string, JsonNode?>> attributes, SpanCapture kinds, bool masked, bool toolSpan, string? scope, bool all = false)
    {
        var result = new Dictionary<string, JsonNode?>(StringComparer.Ordinal);
        foreach (var (key, value) in attributes)
        {
            if (AlwaysStripped(key))
            {
                if (kinds.Http && HttpSet.Contains(key) && UrlAttribute(key, value) is { } url) result[key] = url;
                continue;
            }
            var content = all || IsContentAttribute(key, scope);
            if (!content)
            {
                result[key] = value;
                continue;
            }
            var toolCall = !all && (ToolCallSet.Contains(key) || (toolSpan && !ErrorKeys.Contains(key)));
            if (!(toolCall ? kinds.ToolCalls : kinds.Messages)) continue;
            var mask = !masked || key is "exception.message" or "exception.stacktrace" || (key == "error.message" && IsContentAttribute(key, scope));
            if (!mask) result[key] = value;
            else if (TryMask(value, out var copy)) result[key] = copy;
        }
        return result;
    }

    /// <summary>The text masked as opt-in text is; null when masking withholds it.</summary>
    internal static string? Mask(string text) => EventBuilder.Mask(text);

    /// <summary>A copy of <paramref name="node"/> with every string masked; false when masking withholds one.</summary>
    internal static bool TryMask(JsonNode? node, out JsonNode? masked)
    {
        switch (node)
        {
            case JsonValue v when v.TryGetValue<string>(out var text):
                var m = Mask(text);
                masked = m is null ? null : JsonValue.Create(m);
                return m is not null;
            case JsonArray array:
                var items = new JsonArray();
                foreach (var item in array)
                {
                    if (!TryMask(item, out var mi))
                    {
                        masked = null;
                        return false;
                    }
                    items.Add(mi);
                }
                masked = items;
                return true;
            case JsonObject obj:
                var entries = new JsonObject();
                foreach (var (key, item) in obj)
                {
                    if (!TryMask(item, out var mi))
                    {
                        masked = null;
                        return false;
                    }
                    entries[key] = mi;
                }
                masked = entries;
                return true;
            default:
                masked = node?.DeepClone();
                return true;
        }
    }

    // A kept URL attribute: a string, or each string of an array (others dropped); null when nothing is left.
    private static JsonNode? UrlAttribute(string key, JsonNode? value)
    {
        if (value is JsonValue v && v.TryGetValue<string>(out var text)) return SafeUrl(key, text) is { } safe ? JsonValue.Create(safe) : null;
        if (value is not JsonArray array) return null;
        var kept = new JsonArray();
        foreach (var item in array)
        {
            if (item is JsonValue iv && iv.TryGetValue<string>(out var s) && SafeUrl(key, s) is { } safe) kept.Add(safe);
        }
        return kept.Count > 0 ? kept : null;
    }

    private static string? SafeUrl(string key, string value) => Mask(key == "url.path" ? value : WithoutQuery(value));

    // A URL without its query string and fragment: presigned URLs carry credentials there. Captured media URIs are cut the same way.
    internal static string WithoutQuery(string url) => url.AsSpan().IndexOfAny('?', '#') is var cut and >= 0 ? url[..cut] : url;

    private static bool Is(IReadOnlyDictionary<string, JsonNode?> attributes, string key, string expected) =>
        attributes.TryGetValue(key, out var v) && v is JsonValue value && value.TryGetValue<string>(out var s) && s == expected;

    [GeneratedRegex(EventNamePattern, RegexOptions.CultureInvariant)]
    private static partial Regex ContentEvent();
}
