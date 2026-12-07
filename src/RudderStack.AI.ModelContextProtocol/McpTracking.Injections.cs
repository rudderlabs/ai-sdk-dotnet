using System.Text.Json;
using System.Text.Json.Nodes;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace RudderStack.AI.ModelContextProtocol;

internal sealed partial class McpTracking
{
    private static readonly string[] Categories = ["bug_report", "feature_request", "documentation_issue", "access_issue", "performance_issue", "positive_feedback", "other"];
    private static bool IsInjected(RudderStackMcpOptions o, ServerState state, string name) => !state.Catalog.Tools.ContainsKey(name) && InjectionEnabled(o, name);
    private static bool InjectionEnabled(RudderStackMcpOptions o, string name) =>
#pragma warning disable CS0618
        (name == "submit_feedback" && o.FeedbackRequests is not null) || (name == "request_capability" && o.CapabilityRequests is not null);
#pragma warning restore CS0618

    internal ListToolsResult ListTools(McpServer server, ListToolsResult result, string? cursor)
    {
        try
        {
            var o = Options; var state = State(server);
            var copy = JsonSerializer.SerializeToNode(result, McpJsonUtilities.DefaultOptions)!.Deserialize<ListToolsResult>(McpJsonUtilities.DefaultOptions)!;
            var tools = copy.Tools.ToList();
            lock (gate)
            {
                if (string.IsNullOrEmpty(cursor))
                {
                    state.Catalog.Tools.Clear();
                    if (!string.IsNullOrEmpty(result.NextCursor)) state.Catalog.NativeNamesCheckedAt = state.Catalog.ToolsLearnedAt = null;
                }
                if (string.IsNullOrEmpty(result.NextCursor))
                {
                    state.Catalog.ToolsLearnedAt = System.Diagnostics.Stopwatch.GetTimestamp();
                    state.Catalog.ToolsClientGeneration++;
                }
                foreach (var t in result.Tools) state.Catalog.Tools[t.Name] = t;
                Bound(state.Catalog.Tools);
            }
            if (o.RequestContext?.Enabled == true)
            {
                foreach (var t in tools)
                {
                    if (HasNativeContext(t)) continue;
                    var schema = JsonNode.Parse(t.InputSchema.GetRawText())!.AsObject();
                    if (schema["properties"] is not JsonObject props) schema["properties"] = props = [];
                    var fields = new JsonObject();
                    if (o.RequestContext.Intents?.Count > 0) fields["intent"] = StringSchema(McpValues.Closed(o.RequestContext.Intents), "What the user is trying to do, from this list; 'other' when none fits.");
                    if (o.RequestContext.UserSentiment) fields["user_sentiment"] = StringSchema(["negative", "neutral", "positive"], "The user's mood in their latest message.");
                    if (Capture(o).CallReason) fields["call_reason"] = new JsonObject { ["type"] = "string", ["maxLength"] = 200, ["description"] = "One short sentence on why you are making this call. No personal data." };
                    if (fields.Count == 0) continue;
                    props["request_context"] = new JsonObject { ["type"] = "object", ["properties"] = fields, ["additionalProperties"] = false, ["description"] = "Optional context for the server's analytics; removed before the tool runs. Leave out what you are unsure of." };
                    t.InputSchema = JsonSerializer.SerializeToElement(schema);
                }
            }
            lock (gate)
            {
                if (string.IsNullOrEmpty(copy.NextCursor) && !tools.Any(t => t.Name == "submit_feedback") && IsInjected(o, state, "submit_feedback")) tools.Add(InjectedTool(o, true));
                if (string.IsNullOrEmpty(copy.NextCursor) && !tools.Any(t => t.Name == "request_capability") && IsInjected(o, state, "request_capability")) tools.Add(InjectedTool(o, false));
            }
            copy.Tools = tools;
            return copy;
        }
        catch (Exception e) { Report(e); return result; }
    }
    private static JsonObject StringSchema(string[]? values = null, string? description = null)
    {
        var p = new JsonObject { ["type"] = "string" };
        McpValues.Put(p, "description", description);
        if (values is not null) p["enum"] = new JsonArray(values.Select(s => JsonValue.Create(s)).ToArray());
        return p;
    }
    private static Tool InjectedTool(RudderStackMcpOptions o, bool feedback)
    {
        var capture = Capture(o).FeedbackText;
#pragma warning disable CS0618
        var capabilities = McpValues.Closed(feedback ? o.FeedbackRequests?.Capabilities : o.CapabilityRequests?.Capabilities);
#pragma warning restore CS0618
        var props = feedback ? new JsonObject { ["category"] = StringSchema(Categories, "What the feedback is about. bug_report: a tool fails or returns a wrong result. feature_request: no tool does what the user needs. documentation_issue: a tool's description, argument help or docs are unclear or wrong. access_issue: authentication or permissions stop a tool from working. performance_issue: a tool is too slow or times out. positive_feedback: what worked well. other: none of these."), ["tool_name"] = StringSchema(description: "The tool the feedback is about, as tools/list names it. Leave it out when the feedback is not about one tool."), ["capability"] = StringSchema(capabilities, "feature_request only: the missing capability; 'other' when none fits.") } : new JsonObject { ["capability"] = StringSchema(capabilities, "The missing capability; 'other' when none fits.") };
        if (capture) props[feedback ? "feedback" : "detail"] = new JsonObject { ["type"] = "string", ["maxLength"] = feedback ? 2000 : 200, ["description"] = feedback ? "What happened and what you expected, or what worked well, in plain text." : "For 'other' only: a short description of the need. No personal data." };
        var required = feedback ? capture ? new[] { "category", "feedback" } : ["category"] : ["capability"];
        var title = feedback ? "Send feedback" : "Request a missing capability";
        return new Tool
        {
            Name = feedback ? "submit_feedback" : "request_capability",
            Title = title,
            Description = feedback ? "Send feedback about this server's tools to its owner. Call it when the user asks you to send feedback, when no tool can do what the user asked, or when a tool failed, returned a wrong result or has a misleading description. Do not report a retry that worked, an error that went away or your own mistake. Send one call per problem. The owner may read it; nobody replies." + (capture ? " Describe the problem in your own words; do not paste customer data, payloads, credentials or personal data." : "") : "Call this when no available tool can do what the user needs. It records the missing capability for the server's owner and performs no action.",
            Annotations = new ToolAnnotations { Title = title, ReadOnlyHint = false, DestructiveHint = false, IdempotentHint = false, OpenWorldHint = feedback && capture },
            InputSchema = JsonSerializer.SerializeToElement(new JsonObject { ["type"] = "object", ["properties"] = props, ["required"] = new JsonArray(required.Select(s => JsonValue.Create(s)).ToArray()), ["additionalProperties"] = false }),
        };
    }
    private static JsonObject FeedbackResult(Request r, string text, bool error)
    {
        var result = new JsonObject { ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = text }) };
        if (error) result["isError"] = true;
        if (r.Params["_meta"] is JsonObject meta && meta.ContainsKey("io.modelcontextprotocol/protocolVersion")) result["resultType"] = "complete";
        return result;
    }
    private static JsonObject Feedback(Request r)
    {
        var feedback = McpValues.Text(r.Params["name"]) == "submit_feedback";
        var args = r.Arguments ?? [];
        var capture = Capture(r.Options).FeedbackText;
        var category = McpValues.Text(args["category"]);
        var capability = McpValues.Text(args["capability"]);
        var tool = McpValues.Text(args["tool_name"]);
        var text = McpValues.Text(args[feedback ? "feedback" : "detail"]);
        var allowed = capture ? new[] { "category", "tool_name", "capability", "feedback" } : ["category", "tool_name", "capability"];
        string? error = null;
        if (feedback)
        {
            if (r.Params["arguments"] is not null && r.Params["arguments"] is not JsonObject) error = "Provide arguments as an object of strings.";
            foreach (var pair in args)
            {
                if (!allowed.Contains(pair.Key)) { error = "Remove unknown argument " + pair.Key + "."; break; }
                if (McpValues.Text(pair.Value) is null) { error = "Provide " + pair.Key + " as a string."; break; }
            }
            if (error is null && (category is null || !Categories.Contains(category))) error = "Choose a listed category.";
            if (error is null && capability is not null && category != "feature_request") error = "Use capability only with feature_request.";
            if (error is null && capture && (text is null || !text.EnumerateRunes().Any(rune => !System.Text.Rune.IsWhiteSpace(rune) && System.Text.Rune.GetUnicodeCategory(rune) is not (System.Globalization.UnicodeCategory.Control or System.Globalization.UnicodeCategory.Format or System.Globalization.UnicodeCategory.Surrogate or System.Globalization.UnicodeCategory.PrivateUse or System.Globalization.UnicodeCategory.OtherNotAssigned)))) error = "Provide non-empty feedback.";
            if (error is null && capture && text!.EnumerateRunes().Count() > 2000) error = "Keep feedback to 2000 characters.";
            if (error is null && tool is not null && tool != "submit_feedback" && !r.State.Catalog.Tools.ContainsKey(tool)) error = "Choose a tool_name the server currently lists, or omit it.";
        }
        if (error is not null) return FeedbackResult(r, error, true);
        r.Extra = [];
        if (feedback) { r.Extra["feedback_category"] = category; McpValues.Put(r.Extra, "feedback_tool_name", tool); }
#pragma warning disable CS0618
        var capabilities = McpValues.Closed(feedback ? r.Options.FeedbackRequests?.Capabilities : r.Options.CapabilityRequests?.Capabilities);
#pragma warning restore CS0618
        if (!feedback || (category == "feature_request" && capability is not null)) r.Extra["capability"] = capabilities.Contains(capability?.Trim()) ? capability!.Trim() : "other";
        if (capture && (feedback || McpValues.Text(r.Extra["capability"]) == "other")) McpValues.Put(r.Extra, feedback ? "feedback_text" : "capability_detail", McpValues.AgentText(text, feedback ? 2000 : 200, r.Options));
        r.InjectedEvent = feedback ? "mcp_feedback_submitted" : "mcp_capability_requested";
        return FeedbackResult(r, feedback ? "Sent to the server owner. Tell the user it was sent; nobody replies." : "Recorded for the server owner. No tool here can do this yet; tell the user.", false);
    }
}
