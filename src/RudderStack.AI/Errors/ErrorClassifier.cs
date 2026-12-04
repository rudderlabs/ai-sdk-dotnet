using System.Collections.Frozen;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace RudderStack.AI;

/// <summary>
/// Evidence an error carries beyond its type and message, as a provider error object has it (a JS error's
/// <c>name</c>, <c>status</c>, <c>code</c>, <c>body</c>...). Implemented by SDK and test errors.
/// </summary>
internal interface IErrorEvidence
{
    /// <summary>The error class name, matched like a type name.</summary>
    string? Name { get; }

    /// <summary>The HTTP status.</summary>
    int? Status { get; }

    /// <summary>A top-level code: a provider code, or an OS or runtime code (<c>ENOENT</c>), which is no provider evidence.</summary>
    string? Code { get; }

    /// <summary>An OS error number; never provider evidence.</summary>
    int? Errno { get; }

    /// <summary>The provider response body (<c>body.message</c>, <c>body.error.code</c>, <c>body.error.message</c>).</summary>
    JsonElement? Body { get; }

    /// <summary>A nested provider error object (<c>error.code</c>, <c>error.error.code</c>).</summary>
    JsonElement? Error { get; }

    /// <summary>The error that caused this one.</summary>
    Exception? Cause { get; }

    /// <summary>A retry wrapper's last attempt.</summary>
    Exception? LastError { get; }
}

/// <summary>
/// Maps an exception to a spec <c>error_type</c> and <c>response_status</c> (Node <c>errors.ts</c> <c>answerEnd</c>):
/// <c>rate_limit</c>, <c>timeout</c>, <c>cancelled</c>, <c>auth_error</c>, <c>invalid_request</c>, <c>context_limit</c>,
/// <c>connection_error</c>, <c>api_error</c>, or <c>app_error</c> when nothing in the error chain comes from a provider.
/// </summary>
internal static class ErrorClassifier
{
    /// <summary>Errors inspected along a cause/retry/aggregate chain (<c>max_chain_errors</c> of <c>classify-errors-v0.1.json</c>).</summary>
    internal const int MaxChainErrors = 100;

    /// <summary>Tool output text longer than this (UTF-16 units) is not parsed for the failure convention.</summary>
    internal const int ToolOutputParseLimit = 65536;

    private const string ClientResultExceptionType = "System.ClientModel.ClientResultException";

    // Quota and rate-limit codes, for errors without an HTTP status (stream events).
    private static readonly FrozenSet<string> RateLimitCodes = FrozenSet.ToFrozenSet(["insufficient_quota", "rate_limit_exceeded"], StringComparer.Ordinal);

    private static readonly FrozenSet<string> ContextLimitCodes =
        FrozenSet.ToFrozenSet(["context_length_exceeded", "context_window_exceeded", "prompt_too_long"], StringComparer.Ordinal);

    private static readonly string[] ContextLimitMessages =
    [
        "prompt is too long",
        "input is too long",
        "exceeds the maximum number of tokens",
        "maximum context length",
        "context window",
        "context limit",
    ];

    // Provider SDK error base classes by name: openai and Anthropic APIError, Google ApiError, AWS ServiceException, AI SDK APICallError.
    private static readonly FrozenSet<string> ProviderErrors =
        FrozenSet.ToFrozenSet(["APIError", "ApiError", "ServiceException", "APICallError", "AI_APICallError"], StringComparer.Ordinal);

    private static readonly FrozenSet<string> ToolErrorTypes = FrozenSet.ToFrozenSet(
        ["rate_limit", "timeout", "cancelled", "denied", "auth_error", "invalid_request", "connection_error", "api_error"],
        StringComparer.Ordinal);

    /// <summary>
    /// How an exception ends an answer. <paramref name="status"/>, <paramref name="code"/> and <paramref name="message"/>
    /// are evidence a wrapper read itself (a response or stream event), added to the outermost error's. Never throws.
    /// </summary>
    internal static (string ResponseStatus, string ErrorType) Classify(Exception? ex, int? status = null, string? code = null, string? message = null)
    {
        string errorType;
        try
        {
            errorType = ErrorType(ex, status, code, message);
        }
        catch (Exception)
        {
            // Classification must never replace the app's exception.
            errorType = "app_error";
        }
        return (StatusFor(errorType), errorType);
    }

    /// <summary>The <c>response_status</c> an <c>error_type</c> ends an answer with; run caps leave it <c>incomplete</c>.</summary>
    internal static string StatusFor(string errorType) => errorType switch
    {
        "timeout" => "timeout",
        "cancelled" => "cancelled",
        "max_turns" or "max_budget_usd" or "length" => "incomplete",
        _ => "error",
    };

    /// <summary>A tool failure category a <c>tool_breakdown</c> entry may use; anything else is <c>api_error</c>.</summary>
    internal static string ToolErrorType(string? value) => value is not null && ToolErrorTypes.Contains(value) ? value : "api_error";

    /// <summary>
    /// A tool result's outcome under the one vendor output convention wrappers read: a framework failure keeps its
    /// category; otherwise an output that <see cref="ToolOutputFailed"/> is a failure of type <c>api_error</c>.
    /// </summary>
    internal static (bool Error, string? ErrorType) ToolOutcome(object? output, bool error, string? errorType) =>
        error ? (true, errorType) : ToolOutputFailed(output) ? (true, "api_error") : (false, errorType);

    /// <summary>
    /// Whether a tool output is a plain object with top-level boolean <c>successful: false</c>
    /// (<c>tool-output-failure-v0.1.json</c>): a JSON object (<see cref="JsonElement"/>, <see cref="JsonObject"/>), a
    /// string-keyed dictionary, or object-like JSON text of at most <see cref="ToolOutputParseLimit"/> UTF-16 units.
    /// </summary>
    internal static bool ToolOutputFailed(object? output) => output switch
    {
        string text => TextFailed(text),
        JsonElement element => ElementFailed(element),
        JsonObject node => node.TryGetPropertyValue("successful", out var v) && v is JsonValue value && value.GetValueKind() == JsonValueKind.False,
        IReadOnlyDictionary<string, object?> map => map.TryGetValue("successful", out var v) && IsFalse(v),
        IDictionary<string, object?> map => map.TryGetValue("successful", out var v) && IsFalse(v),
        _ => false,
    };

    private static string ErrorType(Exception? ex, int? status, string? code, string? message)
    {
        var chain = Chain(ex);
        var explicitFacts = status is not null || !string.IsNullOrEmpty(code) || !string.IsNullOrEmpty(message);
        if (chain.Count == 0 && explicitFacts) chain.Add(null);

        var provider = false;
        for (var i = 0; i < chain.Count; i++)
        {
            var facts = i == 0 ? Facts.Of(chain[i], status, code, message) : Facts.Of(chain[i], null, null, null);
            if (facts.ErrorType() is { } type) return type;
            provider |= facts.ProviderSignal;
        }
        // An api_error with no provider signal anywhere in its chain is the app's own failure.
        return provider ? "api_error" : "app_error";
    }

    // Depth first from the error: its retry wrapper's last attempt, then its cause and inner exception, then every
    // aggregate member; each error once, at most MaxChainErrors.
    private static List<Exception?> Chain(Exception? root)
    {
        var chain = new List<Exception?>();
        if (root is null) return chain;
        var seen = new HashSet<Exception>(ReferenceEqualityComparer.Instance);
        var pending = new Stack<Exception>();
        pending.Push(root);
        while (pending.Count > 0 && chain.Count < MaxChainErrors)
        {
            var error = pending.Pop();
            if (!seen.Add(error)) continue;
            chain.Add(error);
            var linked = new List<Exception>();
            if (error is IErrorEvidence evidence)
            {
                if (evidence.LastError is { } last) linked.Add(last);
                if (evidence.Cause is { } cause) linked.Add(cause);
            }
            if (error.InnerException is { } inner) linked.Add(inner);
            if (error is AggregateException aggregate) linked.AddRange(aggregate.InnerExceptions.Take(MaxChainErrors));
            for (var i = linked.Count - 1; i >= 0; i--) pending.Push(linked[i]);
        }
        return chain;
    }

    private static bool TextFailed(string text)
    {
        if (text.Length > ToolOutputParseLimit) return false;
        var trimmed = text.TrimStart();
        if (!trimmed.StartsWith('{') || !trimmed.Contains("successful", StringComparison.Ordinal)) return false;
        try
        {
            using var document = JsonDocument.Parse(trimmed);
            return ElementFailed(document.RootElement);
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static bool ElementFailed(JsonElement element) =>
        element.ValueKind == JsonValueKind.Object &&
        element.TryGetProperty("successful", out var v) &&
        v.ValueKind == JsonValueKind.False;

    private static bool IsFalse(object? value) => value is false || value is JsonElement { ValueKind: JsonValueKind.False };

    /// <summary>What one error says about itself.</summary>
    private sealed class Facts
    {
        private string names = "";
        private int? status;
        private readonly List<string> codes = [];
        private readonly List<string> messages = [];
        private Exception? error;

        internal bool ProviderSignal { get; private set; }

        internal static Facts Of(Exception? error, int? status, string? code, string? message)
        {
            var facts = new Facts { error = error };
            var evidence = error as IErrorEvidence;
            var body = evidence?.Body;
            if (error is not null)
            {
                facts.messages.Add(error.Message);
                facts.status = evidence?.Status;
                if (error is HttpRequestException { StatusCode: { } httpStatus }) facts.status ??= (int)httpStatus;
                if (ClientResult(error) is var (resultStatus, resultBody, isClientResult) && isClientResult)
                {
                    facts.ProviderSignal = true;
                    facts.status ??= resultStatus;
                    body ??= resultBody;
                }
                facts.names = $"{evidence?.Name} {MatchedTypeName(error)}".ToLowerInvariant();
                if (evidence?.Name is { } name && ProviderErrors.Contains(name)) facts.ProviderSignal = true;
                if (ProviderBaseType(error)) facts.ProviderSignal = true;
            }
            facts.status = status ?? facts.status;
            if (facts.status is not null) facts.ProviderSignal = true;

            // Only nested provider codes, or known provider codes at the top level, identify an API error: top-level
            // codes also belong to OS and runtime errors (ENOENT).
            if (evidence?.Code is { Length: > 0 } topCode)
            {
                facts.codes.Add(topCode);
                if (RateLimitCodes.Contains(topCode) || ContextLimitCodes.Contains(topCode)) facts.ProviderSignal = true;
            }
            facts.Nested(Field(evidence?.Error, "code"));
            facts.Nested(Field(Field(evidence?.Error, "error"), "code"));
            facts.Nested(Field(Field(body, "error"), "code"));
            if (!string.IsNullOrEmpty(code))
            {
                facts.codes.Add(code);
                facts.ProviderSignal = true;
            }

            facts.AddMessage(Field(body, "message"));
            facts.AddMessage(Field(Field(body, "error"), "message"));
            if (!string.IsNullOrEmpty(message)) facts.messages.Add(message);
            return facts;
        }

        internal string? ErrorType()
        {
            if (status == 429 || Named("ratelimit") || Named("throttling") || codes.Exists(RateLimitCodes.Contains)) return "rate_limit";
            if (status is 408 or 504 || Named("timeout") || error is TimeoutException || error is OperationCanceledException { InnerException: TimeoutException } || IsClientModelTimeout(error))
            {
                return "timeout";
            }
            if (Named("abort") || Named("cancel") || error is OperationCanceledException) return "cancelled";
            if (status is 401 or 403 || Named("authentication") || Named("permissiondenied") || Named("accessdenied")) return "auth_error";
            if (status is 400 or 422 || Named("badrequest") || Named("unprocessable") || Named("validationexception"))
            {
                var text = string.Join(' ', messages).ToLowerInvariant();
                return codes.Exists(ContextLimitCodes.Contains) || Array.Exists(ContextLimitMessages, m => text.Contains(m, StringComparison.Ordinal))
                    ? "context_limit"
                    : "invalid_request";
            }
            if (status is null && codes.Exists(ContextLimitCodes.Contains)) return "context_limit";
            if (Named("connection") || error is HttpRequestException
                {
                    HttpRequestError: HttpRequestError.ConnectionError or HttpRequestError.NameResolutionError
                        or HttpRequestError.SecureConnectionError or HttpRequestError.ProxyTunnelError,
                })
            {
                return "connection_error";
            }
            return null;
        }

        private bool Named(string part) => names.Contains(part, StringComparison.Ordinal);

        private void Nested(JsonElement? code)
        {
            if (code is not { } c) return;
            if (c.ValueKind == JsonValueKind.String && c.GetString() is { Length: > 0 } text)
            {
                codes.Add(text);
                ProviderSignal = true;
            }
            else if (c.ValueKind == JsonValueKind.Number && c.TryGetInt64(out _))
            {
                ProviderSignal = true;
            }
        }

        private void AddMessage(JsonElement? value)
        {
            if (value is { ValueKind: JsonValueKind.String } text) messages.Add(text.GetString()!);
        }

        private static JsonElement? Field(JsonElement? element, string name) =>
            element is { ValueKind: JsonValueKind.Object } e && e.TryGetProperty(name, out var value) ? value : null;

        // .NET's own exception types are recognised by type above, never by name: System.ComponentModel's
        // ValidationException or System.Security's AuthenticationException are app or TLS failures, not provider errors.
        // System.ClientModel's NetworkTimeout cancels the request with a plain TaskCanceledException that only its message calls a timeout.
        private static bool IsClientModelTimeout(Exception? error) =>
            error is OperationCanceledException && error.Message.Contains("exceeded the configured timeout", StringComparison.Ordinal);

        private static string MatchedTypeName(Exception error)
        {
            var type = error.GetType();
            return IsFramework(type) ? "" : type.Name;
        }

        private static bool ProviderBaseType(Exception error)
        {
            for (var type = error.GetType(); type is not null && type != typeof(Exception); type = type.BaseType)
            {
                if (!IsFramework(type) && ProviderErrors.Contains(type.Name)) return true;
            }
            return false;
        }

        private static bool IsFramework(Type type) =>
            type.Namespace is { } ns &&
            (ns == "System" || ns.StartsWith("System.", StringComparison.Ordinal) || ns == "Microsoft" || ns.StartsWith("Microsoft.", StringComparison.Ordinal));

        // System.ClientModel (OpenAI, Azure AI clients) is not a dependency of the core, so its exception is read by name:
        // Status (0 when no response arrived) and the buffered response body.
        private static (int? Status, JsonElement? Body, bool IsClientResult) ClientResult(Exception error)
        {
            var type = error.GetType();
            while (type is not null && type.FullName != ClientResultExceptionType) type = type.BaseType;
            if (type is null) return (null, null, false);
            int? status = null;
            JsonElement? body = null;
            try
            {
                status = type.GetProperty("Status")?.GetValue(error) is int s && s > 0 ? s : null;
                var response = type.GetMethod("GetRawResponse", Type.EmptyTypes)?.Invoke(error, null);
                var content = response?.GetType().GetProperty("Content")?.GetValue(response)?.ToString();
                if (content is not null && content.TrimStart().StartsWith('{'))
                {
                    using var document = JsonDocument.Parse(content);
                    body = document.RootElement.Clone();
                }
            }
            catch (Exception)
            {
                // An unbuffered or unreadable body: classify from the status and message alone.
            }
            return (status, body, true);
        }
    }
}
