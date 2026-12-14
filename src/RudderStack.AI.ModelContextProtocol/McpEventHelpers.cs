using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace RudderStack.AI.ModelContextProtocol;

/// <summary>Identity and server-owned transport details for experimental MCP Events.</summary>
public record McpEventsIdentity
{
    /// <summary>Explicit user, preferred over callback identity.</summary>
    public string? UserId { get; init; }
    /// <summary>Explicit account, preferred over callback identity.</summary>
    public string? AccountId { get; init; }
    /// <summary>Verified context for a synchronous identity callback.</summary>
    public McpIdentifyContext? AuthInfo { get; init; }
    /// <summary>Transport-issued session ID; never pass an unverified client header.</summary>
    public string? SessionId { get; init; }
    /// <summary>Client name, sanitized before emission.</summary>
    public string? ClientName { get; init; }
}

/// <summary>One experimental webhook subscription change.</summary>
public sealed record McpSubscriptionChange : McpEventsIdentity
{
    /// <summary>created, refreshed, unsubscribed, revoked, expired or callback_failed.</summary>
    public required string Action { get; init; }
    /// <summary>Server-owned subscription ID.</summary>
    public required string SubscriptionId { get; init; }
    /// <summary>Subscribed event name.</summary>
    public required string EventName { get; init; }
    /// <summary>Filter arguments; only names are emitted.</summary>
    public JsonObject? Arguments { get; init; }
    /// <summary>Delivery mode, such as webhook.</summary>
    public string? DeliveryMode { get; init; }
    /// <summary>Granted lifetime in milliseconds; schedules an expired change.</summary>
    public long? TtlMs { get; init; }
    /// <summary>Whether the subscription resumed from a cursor.</summary>
    public bool? ResumedFromCursor { get; init; }
    /// <summary>Whether requested history was truncated.</summary>
    public bool? HistoryTruncated { get; init; }
    /// <summary>Failure category for callback_failed.</summary>
    public string? FailureReason { get; init; }
}

/// <summary>One experimental webhook delivery.</summary>
public sealed record McpEventDelivery : McpEventsIdentity
{
    /// <summary>Server-owned subscription ID.</summary>
    public required string SubscriptionId { get; init; }
    /// <summary>Update name; absent becomes unknown.</summary>
    public string? EventName { get; init; }
    /// <summary>Stable update ID across retries.</summary>
    public required string EventId { get; init; }
    /// <summary>Payload, used only to measure byte size.</summary>
    public object? Payload { get; init; }
    /// <summary>Update occurrence time for acknowledged latency.</summary>
    public DateTimeOffset? OccurredAt { get; init; }
}

/// <summary>The application's webhook sender outcome.</summary>
public sealed record McpEventDeliveryOutcome
{
    /// <summary>Final HTTP response status.</summary>
    public int? HttpStatus { get; init; }
    /// <summary>Delivery attempts, including retries.</summary>
    public int? AttemptCount { get; init; }
    /// <summary>Optional acknowledged, rejected or gave_up override.</summary>
    public string? DeliveryStatus { get; init; }
}

public static partial class RudderStackMcpExtensions
{
    /// <summary>Tracks local capability rejection as well as messages; rethrows the original SDK error.</summary>
    public static async ValueTask<ElicitResult> ElicitWithRudderStackAsync(this McpServer server, ElicitRequestParams parameters, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(server);
        var parent = McpTracking.Current;
        if (parent is null && McpTracking.Owners.TryGetValue(server.ServerOptions, out var tracker)) parent = tracker.Standalone(server);
        using var scope = McpTracking.Enter(parent);
        var sent = parent?.ElicitationSends;
        var start = Stopwatch.GetTimestamp();
        try { return await server.ElicitAsync(parameters, cancellationToken).ConfigureAwait(false); }
        catch (Exception e) when (e is InvalidOperationException or ArgumentException or OperationCanceledException)
        {
            if (parent is not null && sent == parent.ElicitationSends)
            {
                var errorType = cancellationToken.IsCancellationRequested ? "cancelled" : "invalid_request";
                var duration = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                // Names, not the schema, wait for the caller's identity; a schema that fails to encode costs the names.
                JsonArray? fields = null;
                try { if (McpTracking.Capture(parent.Options).Fallback) fields = McpValues.RequestedFields(JsonSerializer.SerializeToNode(parameters, McpJsonUtilities.DefaultOptions)); }
                catch (Exception) { }
                async Task Record()
                {
                    try
                    {
                        await parent.Ready.ConfigureAwait(false);
                        var p = parent.Base.DeepClone().AsObject();
                        p["elicitation_action"] = "cancel"; p["error_type"] = errorType;
                        p["duration_ms"] = duration;
                        if (parent.Message.Method == "tools/call") { p["tool_name"] = parent.Name; p["request_id"] = McpValues.RequestId(parent.Message.Id.Id); }
                        if (fields is not null && McpTracking.Capture(parent.Options).Fallback) p["requested_fields"] = fields;
                        McpTracking.Send(parent, "mcp_elicitation_completed", p);
                    }
                    catch (Exception trackingError) { McpTracking.Report(trackingError); }
                }
                if (parent.Message.Method == "tools/call") FlushCoordinator.TrackPending(Record());
                else BackgroundRunner.TrackPending(Record);
            }
            throw;
        }
    }

    /// <summary>Records an experimental MCP Events subscription change when McpEvents is enabled.</summary>
    public static void TrackMcpEventSubscription(this McpServer server, McpSubscriptionChange change)
    {
        ArgumentNullException.ThrowIfNull(server);
        ArgumentNullException.ThrowIfNull(change);
        if (McpTracking.Owners.TryGetValue(server.ServerOptions, out var tracker)) tracker.Subscription(server, change);
    }

    /// <summary>Wraps the application's sender; preserves its result and exceptions.</summary>
    public static Func<McpEventDelivery, CancellationToken, Task<McpEventDeliveryOutcome>> WrapMcpEventSender(this McpServer server, Func<McpEventDelivery, CancellationToken, Task<McpEventDeliveryOutcome>> sender)
    {
        ArgumentNullException.ThrowIfNull(server);
        ArgumentNullException.ThrowIfNull(sender);
        return async (delivery, ct) =>
        {
            McpEventDeliveryOutcome? result = null;
            try { result = await sender(delivery, ct).ConfigureAwait(false); return result; }
            finally
            {
                if (McpTracking.Owners.TryGetValue(server.ServerOptions, out var tracker)) tracker.Delivery(server, delivery, result);
            }
        };
    }
}
