extern alias Rudder;

using System.Security.Claims;
using System.Text.Json.Nodes;
using Rudder::RudderStack;

namespace RudderStack.AI.ModelContextProtocol;

/// <summary>Tracking options for one MCP server registration.</summary>
public sealed class RudderStackMcpOptions
{
    /// <summary>Client; otherwise the process-wide configured client.</summary>
    public IRudderAnalyticsClient? Analytics { get; set; }
    /// <summary>Resolves verified identity once per request; failures produce anonymous events.</summary>
    public Func<McpIdentifyContext, CancellationToken, ValueTask<McpIdentity?>>? IdentifyAsync { get; set; }
    /// <summary>Client fallback before remembered initialize information.</summary>
    public Func<McpIdentifyContext, McpClientInfo?>? ResolveClient { get; set; }
    /// <summary>Client fallback before the HTTP User-Agent.</summary>
    public Func<McpIdentifyContext, McpClientInfo?>? ClientInfoFallback { get; set; }
    /// <summary>Classifies an isError result using a spec MCP error category.</summary>
    public Func<string, JsonObject, string?>? ClassifyToolError { get; set; }
    /// <summary>Names the real tool behind a registered run tool from its arguments; sent as resolved_tool_name.</summary>
    public Func<string, JsonObject, string?>? ResolveToolName { get; set; }
    /// <summary>Customer-named events keyed by registered tool name.</summary>
    public IReadOnlyDictionary<string, ToolEventRule>? EventRules { get; set; }
    /// <summary>Optional schema context injection.</summary>
    public McpRequestContextOptions? RequestContext { get; set; }
    /// <summary>Null means 24 hours; zero reports every eligible request and disables remembering.</summary>
    public TimeSpan? ClientSeenWindow { get; set; }
    /// <summary>Per-kind content policy, above the process-wide policy.</summary>
    public CaptureContentPolicy? CaptureContent { get; set; }
    /// <summary>Enables the injected submit_feedback tool.</summary>
    public McpFeedbackRequestOptions? FeedbackRequests { get; set; }
    /// <summary>Deprecated missing-capability tool; cannot coexist with FeedbackRequests.</summary>
    [Obsolete("Use FeedbackRequests instead.")]
    public McpCapabilityRequestOptions? CapabilityRequests { get; set; }
    /// <summary>Enables the experimental subscription and delivery helpers.</summary>
    public bool McpEvents { get; set; }
    /// <summary>stdio, streamable_http or sse; HTTP is detected from the request context.</summary>
    public string? Transport { get; set; }
    /// <summary>Overrides the server's own name.</summary>
    public string? ServerName { get; set; }
    /// <summary>Overrides built-in masking; sensitive text remains withheld when false.</summary>
    public bool? Redact { get; set; }
    /// <summary>Runs after built-in masking; a failure withholds the field.</summary>
    public Func<string, string>? RedactHook { get; set; }
}

/// <summary>Original request values for identity and client callbacks; arguments are never emitted automatically.</summary>
public sealed record McpIdentifyContext
{
    /// <summary>The request's verified principal.</summary>
    public ClaimsPrincipal? User { get; init; }
    /// <summary>The original tool name.</summary>
    public string? ToolName { get; init; }
    /// <summary>A copy of the original arguments.</summary>
    public JsonObject? Arguments { get; init; }
    /// <summary>A copy of request metadata.</summary>
    public JsonObject? Metadata { get; init; }
    /// <summary>Selected HTTP headers; empty for stdio.</summary>
    public IReadOnlyDictionary<string, string> Headers { get; init; } = new Dictionary<string, string>();
}

/// <summary>Request identity; raw identifiers scope in-memory state before wire caps.</summary>
public sealed record McpIdentity
{
    /// <summary>OAuth subject.</summary>
    public string? UserId { get; init; }
    /// <summary>Anonymous identity when no user is known.</summary>
    public string? AnonymousId { get; init; }
    /// <summary>Workspace or tenant.</summary>
    public string? AccountId { get; init; }
    /// <summary>Registered OAuth application.</summary>
    public string? OAuthClientId { get; init; }
    /// <summary>Granted scopes.</summary>
    public IReadOnlyList<string>? TokenScopes { get; init; }
    /// <summary>Authentication method; defaults to oauth for authenticated requests, otherwise none.</summary>
    public string? AuthMethod { get; init; }
    /// <summary>Coarse country; never an IP.</summary>
    public string? Country { get; init; }
}

/// <summary>Sanitized client name and version.</summary>
public sealed record McpClientInfo
{
    /// <summary>Client product name.</summary>
    public string? Name { get; init; }
    /// <summary>Client version.</summary>
    public string? Version { get; init; }
}

/// <summary>Optional request_context schema.</summary>
public sealed record McpRequestContextOptions
{
    /// <summary>Enables injection for tools without a native request_context argument.</summary>
    public bool Enabled { get; init; }
    /// <summary>Closed intent list; other is always added.</summary>
    public IReadOnlyList<string>? Intents { get; init; }
    /// <summary>Offers negative, neutral and positive; defaults to true.</summary>
    public bool UserSentiment { get; init; } = true;
}

/// <summary>Known missing capabilities for submit_feedback.</summary>
public sealed record McpFeedbackRequestOptions
{
    /// <summary>Closed capability list; other is always added.</summary>
    public IReadOnlyList<string>? Capabilities { get; init; }
}

/// <summary>Deprecated request_capability configuration.</summary>
public sealed record McpCapabilityRequestOptions
{
    /// <summary>Closed capability list; other is always added.</summary>
    public IReadOnlyList<string>? Capabilities { get; init; }
}
