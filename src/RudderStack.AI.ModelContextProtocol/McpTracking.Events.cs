using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace RudderStack.AI.ModelContextProtocol;

internal sealed partial class McpTracking
{
    private readonly Dictionary<string, SubscriptionExpiry> subscriptions = new(StringComparer.Ordinal);
    private sealed class SubscriptionExpiry
    {
        internal ITimer? Timer;
        internal long Remaining;
    }
    private void ExpireSubscription(string key, SubscriptionExpiry expiry, McpServer server, McpSubscriptionChange change)
    {
        lock (gate)
        {
            if (!subscriptions.TryGetValue(key, out var active) || !ReferenceEquals(active, expiry)) return;
            expiry.Timer?.Dispose();
            if (expiry.Remaining == 0)
            {
                subscriptions.Remove(key);
                Subscription(server, change with { Action = "expired", TtlMs = null, ResumedFromCursor = null, HistoryTruncated = null });
                return;
            }
            var step = Math.Min(expiry.Remaining, int.MaxValue);
            expiry.Remaining -= step;
            expiry.Timer = RudderStackAI.Clock.CreateTimer(_ => ExpireSubscription(key, expiry, server, change), null, TimeSpan.FromMilliseconds(step), Timeout.InfiniteTimeSpan);
        }
    }
    private Request EventsContext(McpServer server, McpEventsIdentity supplied)
    {
        var o = Options;
        McpIdentity id = new();
        if (supplied.AuthInfo is { } auth && o.IdentifyAsync is { } identify)
        {
            try
            {
                var result = identify(auth, CancellationToken.None);
                // Node's draft helpers accept only synchronous identity; explicit identity is preferred.
                if (result.IsCompletedSuccessfully) id = result.Result ?? new();
                else _ = ObserveIdentity(result.AsTask());
            }
            catch (Exception e) { CallbackError(e, "identify"); }
        }
        id = id with { UserId = supplied.UserId ?? id.UserId, AccountId = supplied.AccountId ?? id.AccountId };
        var p = new JsonObject { ["server_name"] = McpValues.Opaque(o.ServerName) ?? McpValues.Opaque(server.ServerOptions.ServerInfo?.Name) ?? "unknown" };
        McpValues.Put(p, "server_version", McpValues.Opaque(server.ServerOptions.ServerInfo?.Version));
        McpValues.Put(p, "account_id", McpValues.Opaque(id.AccountId));
        McpValues.Put(p, "mcp_session_id", McpValues.Opaque(supplied.SessionId));
        McpValues.Put(p, "client_name", McpValues.ClientText(supplied.ClientName));
        return new() { Server = server, State = State(server), Options = o, Identity = id, Message = new JsonRpcRequest { Id = new RequestId(0), Method = "events" }, Params = [], Base = p, Scope = "", Owner = "", ClientKey = "" };
    }
    private static async Task ObserveIdentity(Task<McpIdentity?> task)
    {
        try { await task.ConfigureAwait(false); } catch (Exception e) { CallbackError(e, "identify"); }
    }
    internal void Subscription(McpServer server, McpSubscriptionChange change)
    {
        try
        {
            if (!Options.McpEvents || string.IsNullOrEmpty(change.SubscriptionId) || string.IsNullOrEmpty(change.EventName) || change.Action is not ("created" or "refreshed" or "unsubscribed" or "revoked" or "expired" or "callback_failed")) return;
            var r = EventsContext(server, change); var p = r.Base;
            p["subscription_action"] = change.Action; p["subscription_id"] = change.SubscriptionId; p["event_name"] = change.EventName;
            if (change.Arguments is { } args) p["argument_keys"] = McpValues.Names(args.Select(a => a.Key).OrderBy(k => k, McpValues.CodePointOrder));
            McpValues.Put(p, "delivery_mode", change.DeliveryMode);
            if (change.TtlMs is >= 0) p["ttl_ms"] = change.TtlMs;
            if (change.ResumedFromCursor is { } resumed) p["resumed_from_cursor"] = resumed;
            if (change.HistoryTruncated is { } truncated) p["history_truncated"] = truncated;
            if (change.Action == "callback_failed") McpValues.Put(p, "failure_reason", change.FailureReason);
            Send(r, "mcp_event_subscription_changed", p);
            var key = JsonSerializer.Serialize(new[] { McpValues.Text(p["server_name"]), change.SubscriptionId });
            lock (gate)
            {
                if (subscriptions.Remove(key, out var timer)) timer.Timer?.Dispose();
                if (change.Action is "created" or "refreshed" && change.TtlMs is >= 0)
                {
                    var step = Math.Min(change.TtlMs.Value, int.MaxValue);
                    var expiry = new SubscriptionExpiry { Remaining = change.TtlMs.Value - step };
                    subscriptions[key] = expiry;
                    expiry.Timer = RudderStackAI.Clock.CreateTimer(_ => ExpireSubscription(key, expiry, server, change), null, TimeSpan.FromMilliseconds(step), Timeout.InfiniteTimeSpan);
                    while (subscriptions.Count > MaxEntries) { var oldest = subscriptions.Keys.First(); subscriptions[oldest].Timer?.Dispose(); subscriptions.Remove(oldest); }
                }
            }
        }
        catch (Exception e) { Report(e); }
    }
    internal void Delivery(McpServer server, McpEventDelivery delivery, McpEventDeliveryOutcome? outcome)
    {
        try
        {
            if (!Options.McpEvents || string.IsNullOrEmpty(delivery.SubscriptionId) || string.IsNullOrEmpty(delivery.EventId)) return;
            var r = EventsContext(server, delivery); var p = r.Base;
            var status = outcome?.DeliveryStatus ?? (outcome?.HttpStatus switch { >= 200 and < 300 => "acknowledged", 410 or 413 => "rejected", _ => "gave_up" });
            p["subscription_id"] = delivery.SubscriptionId; p["event_name"] = string.IsNullOrEmpty(delivery.EventName) ? "unknown" : delivery.EventName; p["event_id"] = delivery.EventId; p["delivery_status"] = status;
            if (outcome?.HttpStatus is { } http) p["http_status"] = http;
            if (outcome?.AttemptCount is >= 1) p["attempt_count"] = outcome.AttemptCount;
            if (status == "acknowledged" && delivery.OccurredAt is { } occurred) p["delivery_latency_ms"] = Math.Max(0, (RudderStackAI.Clock.GetUtcNow() - occurred).TotalMilliseconds);
            if (delivery.Payload is { } payload) p["payload_size_bytes"] = payload is byte[] bytes ? bytes.Length : payload is string text ? Encoding.UTF8.GetByteCount(text) : ValueSize.Of(payload);
            Send(r, "mcp_event_delivered", p);
        }
        catch (Exception e) { Report(e); }
    }
}
