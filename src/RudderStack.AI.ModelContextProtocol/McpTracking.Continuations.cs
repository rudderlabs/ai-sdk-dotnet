using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace RudderStack.AI.ModelContextProtocol;

internal sealed partial class McpTracking
{
    private static readonly BoundedMap<(Request Request, DateTimeOffset Until, JsonArray? RequestedFields)> continuations = [];
    // Continuation ownership must resolve before catalog metadata is ready.
    private static string InputKey(Request r, string key, string? state) => JsonSerializer.Serialize(new[] { McpValues.Text(r.Base["server_name"]), r.Identity.AccountId, r.Identity.UserId, r.Identity.UserId is null ? r.Identity.AnonymousId : null, r.Scope, state is null ? "tool" : "state", state ?? McpValues.Text(r.Params["name"]) ?? r.Name, key });
    private static BoundedMap<(Request Request, DateTimeOffset Until, JsonArray? RequestedFields)> Continuations(Request r) => r.Server.SessionId is not null ? r.State.Continuations : continuations;
    /// <summary>When calls last waited under one continuation key at once.</summary>
    private static readonly BoundedMap<DateTimeOffset> sharedKeys = [];
    private static BoundedMap<DateTimeOffset> SharedKeys(Request r) => r.Server.SessionId is not null ? r.State.SharedKeys : sharedKeys;
    private static void InputRequired(Request r, JsonObject result)
    {
        if (result["inputRequests"] is not JsonObject requests) return;
        var (map, sharedAt) = (Continuations(r), SharedKeys(r));
        var capture = Capture(r.Options).Fallback;
        // Masking the names runs outside the shared lock.
        var elicitations = requests.Where(pair => pair.Value is JsonObject input && McpValues.Text(input["method"]) == "elicitation/create")
            .Select(pair => (pair.Key, Fields: capture ? McpValues.RequestedFields(pair.Value!["params"]) : null)).ToArray();
        lock (gate)
        {
            if (r.State.Ended) return;
            var now = RudderStackAI.Clock.GetUtcNow();
            foreach (var (key, fields) in elicitations)
            {
                var k = InputKey(r, key, McpValues.Text(result["requestState"]));
                // Calls waiting under one key can't tell their retries apart, nor can later calls while one
                // of them may still retry: no names, not another call's.
                var shared = (map.TryGetValue(k, out var waiting) && waiting.Until > now) || (sharedAt.TryGetValue(k, out var at) && at + TimeSpan.FromHours(1) > now);
                if (shared) sharedAt[k] = now;
                map[k] = (r, now + TimeSpan.FromHours(1), shared ? null : fields);
            }

            Bound(map); Bound(sharedAt);
        }
    }
    private static Action? InputResponses(Request r)
    {
        if (r.Params["inputResponses"] is not JsonObject responses) return null;
        Request? position = null;
        var completed = new List<(string Action, Request? Original, JsonArray? Fields)>();
        foreach (var pair in responses)
        {
            var action = pair.Value is JsonObject response ? McpValues.Text(response["action"]) : null;
            if (action is not ("accept" or "decline" or "cancel")) continue;
            Request? original = null; JsonArray? fields = null;
            lock (gate)
            {
                if (Continuations(r).Remove(InputKey(r, pair.Key, McpValues.Text(r.Params["requestState"])), out var entry) && entry.Until > RudderStackAI.Clock.GetUtcNow()) (original, fields) = (entry.Request, entry.RequestedFields);
            }
            position ??= original;
            completed.Add((action, original, fields));
        }
        if (r.Scope.Length > 0)
        {
            if (position is null)
            {
                Position(r);
            }
            else
            {
                r.Counter = position.Counter;
                foreach (var key in new[] { "call_index", "ms_since_previous_call" })
                    if (position.Extra[key] is { } value) r.Extra[key] = value.DeepClone();
            }
            r.Extra.Remove("retry_count");
        }
        // Emit continuation metadata only after the catalog resolves the tool name.
        return () =>
        {
            foreach (var (action, original, fields) in completed)
            {
                var p = r.Base.DeepClone().AsObject(); p["tool_name"] = r.Name; p["elicitation_action"] = action;
                if (original is not null)
                {
                    p["request_id"] = McpValues.RequestId(original.Message.Id.Id);
                    // The retry's arrival ends the user's response interval; catalog discovery only delays publication.
                    p["duration_ms"] = Stopwatch.GetElapsedTime(original.End ?? original.Start, r.Arrived).TotalMilliseconds;
                    if (fields is not null && Capture(r.Options).Fallback) p["requested_fields"] = fields.DeepClone();
                }
                Send(r, "mcp_elicitation_completed", p);
            }
        };
    }
}
