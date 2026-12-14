using static RudderStack.AI.Check.Json;
using static RudderStack.AI.Check.Python;

namespace RudderStack.AI.Check;

internal sealed class Counter : Dictionary<string, int>
{
    internal int CountOf(string key) => this.GetValueOrDefault(key);
    internal void Add(string key) => this[key] = CountOf(key) + 1;
    internal string Repr() => Python.Repr(this.ToDictionary(p => p.Key, p => (object?)p.Value));
}

internal static class Events
{
    internal static readonly string[] SdkNames = ["@rudderstack/ai", "ai-sdk-dotnet", "ai-sdk-go", "rudderstack-ai"];
    private static readonly HashSet<string> SpecEvents = ["ai_user_prompt_created", "ai_response_received", "ai_task_started", "ai_user_action", "ai_interaction_classified", "ai_interaction_scored", "ai_llm_response_received", "ai_limit_reached"];
    private static readonly HashSet<string> ClientCopies = ["ai_user_prompt_created", "ai_response_received", "ai_user_action"];
    private static readonly string[] FailureStatuses = ["cancelled", "error", "incomplete", "timeout"];
    private static readonly HashSet<string> ClientOnly = ["ai_assistant_opened", "ai_assistant_closed", "ai_conversation_started", "ai_conversation_switched", "ai_conversation_renamed", "ai_conversation_deleted", "ai_conversation_pinned", "ai_conversation_shared", "ai_agent_selected", "ai_suggestion_shown", "ai_feedback_requested"];
    private static readonly HashSet<string> McpEvents = ["mcp_client_seen", "mcp_tool_called", "mcp_elicitation_completed", "mcp_capability_requested", "mcp_feedback_submitted", "mcp_resource_read", "mcp_prompt_used", "mcp_event_subscription_changed", "mcp_event_delivered"];
    private static readonly HashSet<string> OptionalFeature = ["ai_interaction_scored", "ai_limit_reached", "ai_otel_span"];
    private static readonly HashSet<string> KnownEvents = [.. SpecEvents, .. McpEvents, .. ClientOnly, "ai_otel_span"];
    private static readonly string[] RequestContextFields = ["intent", "user_sentiment", "call_reason"];
    private static readonly string[] AnswerBound = ["ai_user_action", "ai_interaction_scored", "ai_interaction_classified", "ai_llm_response_received"];
    private static readonly HashSet<string> TurnEvents = ["ai_user_prompt_created", "ai_response_received"];
    private static readonly string[] Content = ["prompt_text", "response_text", "explanation", "call_reason", "capability_detail", "error_message", "input_messages", "output_text", "output_tool_calls"];
    private static readonly string[] RawMcp = ["arguments", "args", "params", "result", "results", "content", "structuredContent", "uri", "request"];
    private static readonly string[] RunFields = ["task_name", "trigger_source", "trigger_event_id", "conversation_id", "account_id", "on_behalf_of", "parent_interaction_id", "llm_call_count", "total_tokens"];
    private static readonly string[] McpCallFields = ["server_name", "client_name", "protocol_version", "tool_name", "tool_status", "error_type", "intent", "user_sentiment"];
    internal static bool IsSdkName(object? value) => value is string s && SdkNames.Contains(s);
    internal static bool AiName(string name) => name.StartsWith("ai_", StringComparison.Ordinal) || name.StartsWith("mcp_", StringComparison.Ordinal);
    private static Dictionary<string, object?> Pick(Dictionary<string, object?> m, string[] fields) => fields.ToDictionary(k => k, k => Get(m, k));
    internal static Dictionary<string, object?> Wrapper(Dictionary<string, object?> m) => Obj(Get(Obj(Get(m, "context")), "wrapperLibrary"));
    internal static bool IsClientEvent(Dictionary<string, object?> m, List<string>? expectLegacy = null, HashSet<string>? clientNames = null)
    {
        var name = Text(Get(m, "event"));
        var props = Obj(Get(m, "properties"));
        var tool = !AiName(name) && (props.ContainsKey("tool_name") || props.ContainsKey("tool_status"));
        return Is(Get(props, "source"), "client") && ((clientNames ?? [.. ClientCopies, .. ClientOnly]).Contains(name)
            || (tool && ((props.ContainsKey("conversation_id") && props.ContainsKey("interaction_id")) || (Wrapper(m).Count == 0 && !(expectLegacy ?? []).Contains(name)))));
    }
    private sealed class Sides
    {
        internal Counter Server { get; } = [];
        internal Counter Client { get; } = [];
    }
    internal static int Check(List<Dictionary<string, object?>> messages, Schemas schemas, Arguments opts, Action<string> print, TextWriter stderr)
    {
        var problems = new List<string>();
        var notes = new List<string>();
        var mcpIntents = new Dictionary<string, HashSet<string>>();
        foreach (var entry in opts.List("mcp-intent"))
        {
            var colon = entry.LastIndexOf(':');
            var server = colon < 0 ? "" : entry[..colon];
            if (!mcpIntents.TryGetValue(server, out var allowed)) mcpIntents[server] = allowed = [];
            allowed.Add(entry[(colon + 1)..]);
        }
        var events = Tracks(messages);
        var byInteraction = new Dictionary<string, Counter>();
        var conversations = new Dictionary<string, HashSet<string>>();
        var names = new Counter();
        var legacy = new Counter();
        var clientsSeen = new Counter();
        var answers = new Dictionary<string, Dictionary<string, object?>>();
        var declared = new Counter();
        var actions = new Dictionary<string, Sides>();
        Sides ActionsOf(string iid)
        {
            if (!actions.TryGetValue(iid, out var found)) actions[iid] = found = new();
            return found;
        }
        var surfaces = new Dictionary<string, object?>();
        var clientSurfaces = new Dictionary<string, object?>();
        var features = new Dictionary<string, object?>();
        var clientFeatures = new Dictionary<string, object?>();
        var scopes = new Dictionary<string, Dictionary<string, HashSet<string>>>();
        var runs = new List<Dictionary<string, object?>>();
        var toolCalls = new List<Dictionary<string, object?>>();
        static int At(Counter c, string name, string side) => c.CountOf(name + " " + side);
        var clientNames = Obj(Get(schemas.Client, "$defs")).Keys.Where(n => n.StartsWith("ai_", StringComparison.Ordinal)).ToHashSet();
        var browserEvents = 0;
        var policy = opts.Policy(stderr);
        for (var i = 0; i < events.Count; i++)
        {
            var m = events[i];
            var name = Text(Get(m, "event"));
            var props = Obj(Get(m, "properties"));
            var user = Or(Get(m, "userId"), Get(m, "user_id"));
            var anon = Or(Get(m, "anonymousId"), Get(m, "anonymous_id"));
            var context = Obj(Get(m, "context"));
            var w = Wrapper(m);
            var isClient = IsClientEvent(m, opts.List("expect-legacy"), clientNames);
            if (isClient) browserEvents++;
            var where = $"#{i} {name}";
            var aiName = SpecEvents.Contains(name) || McpEvents.Contains(name) || ClientOnly.Contains(name);
            var foreign = w.Count > 0 && !IsSdkName(Get(w, "name")) && (!aiName || opts.List("expect-legacy").Contains(name));
            if ((w.Count == 0 || foreign) && !isClient)
            {
                legacy.Add(name);
                if (ClientOnly.Contains(name) && !opts.List("expect-legacy").Contains(name))
                    problems.Add($"{where}: client-only event without source: client (pass --expect-legacy {name} if it is a legacy event)");
                else if ((SpecEvents.Contains(name) || McpEvents.Contains(name)) && !opts.List("expect-legacy").Contains(name))
                    problems.Add($"{where}: no context.wrapperLibrary (not sent by the AI SDK; pass --expect-legacy {name} if it is a legacy event)");
                continue;
            }
            names.Add(name);
            var isMcp = McpEvents.Contains(name) || (!isClient && Is(Get(w, "integration"), "mcp"));
            var isTracing = Is(Get(w, "integration"), "tracing") || Is(Get(w, "integration"), "tracing/vercel-ai-sdk");
            var isSpan = name == "ai_otel_span" || (!isClient && isTracing && !KnownEvents.Contains(name));
            var isDeclared = !AiName(name) && !isSpan;
            if (!Truthy(user) && !Truthy(anon)) problems.Add($"{where}: no userId or anonymousId");
            if (!isDeclared && !isSpan && !isClient && !KnownEvents.Contains(name)) problems.Add($"{where}: not an AI events spec name (misspelled?)");
            if (ClientOnly.Contains(name) && !isClient) problems.Add($"{where}: client-only event without source: client");
            if (isClient)
                foreach (var e in schemas.Errors(schemas.Client, AiName(name) ? name : "declared_tool_event", props)) problems.Add($"{where} (client schema): {e}");
            var definition = isDeclared ? isMcp ? "mcp_declared_tool_event" : "declared_tool_event" : name;
            if (SpecEvents.Contains(name) || McpEvents.Contains(name) || isDeclared)
            {
                if (Is(Get(props, "source"), "client") && !ClientCopies.Contains(name) && !isClient) problems.Add($"{where}: source: client on an event the browser never sends");
                foreach (var e in schemas.Errors(schemas.Spec, definition, props)) problems.Add($"{where} (spec): {e}");
            }
            if (!isClient && !isTracing && !Is(Get(w, "specVersion"), "0.3.0") && !Is(Get(w, "specVersion"), "0.4.0"))
                problems.Add($"{where}: context.wrapperLibrary.specVersion is {Repr(Get(w, "specVersion"))}");
            if (!isClient && !IsSdkName(Get(w, "name"))) problems.Add($"{where}: context.wrapperLibrary.name is {Repr(Get(w, "name"))}, not one of {Repr(SdkNames)}");
            var optionalFeature = (OptionalFeature.Contains(name) || isSpan) && !props.ContainsKey("feature");
            var feature = Get(props, "feature");
            if (opts.List("feature").Count > 0 && !isMcp && !optionalFeature && (isClient || name != "ai_user_action") && !(feature is string f && opts.List("feature").Contains(f)))
                problems.Add($"{where}: feature {Repr(feature)} not in {Repr(opts.List("feature"))}");
            var system = name != "ai_feedback_requested" && Is(Get(props, "trigger"), "system");
            var optionalSurface = name == "ai_user_action" && !isClient && !props.ContainsKey("surface");
            var surface = Get(props, "surface");
            if (opts.List("surface").Count > 0 && !system && !optionalSurface && (isClient || ClientCopies.Contains(name)) && !(surface is string s && opts.List("surface").Contains(s)))
                problems.Add($"{where}: surface {Repr(surface)} not in {Repr(opts.List("surface"))}");
            var leaked = Content.Where(k => props.ContainsKey(k) && !policy.Keeps(k)).ToList();
            if (!policy.Keeps("feedback_text") && Obj(Get(props, "action_details")).ContainsKey("feedback_text")) leaked.Add("feedback_text");
            if (policy.IntentSummaryOff && props.ContainsKey("intent_summary")) leaked.Add("intent_summary");
            if (!policy.Fallback && name == "mcp_elicitation_completed" && props.ContainsKey("requested_fields")) leaked.Add("requested_fields");
            if (leaked.Count > 0) problems.Add($"{where}: content sent with capture off: {Repr(Sorted(leaked))}");
            if (system && Truthy(user)) problems.Add($"{where}: system-triggered event carries userId {Repr(user)}");
            var userId = opts.Value("user-id");
            if (!system && !isClient && (name == "ai_user_prompt_created" || name == "ai_response_received"))
            {
                if (Truthy(userId) && !Truthy(user)) problems.Add($"{where}: no userId, expected {Repr(userId)}");
                else if (Truthy(userId) && !Is(user, userId!)) problems.Add($"{where}: userId {Repr(user)}, expected {Repr(userId)}");
                if (opts.Flag("expect-session") && !Truthy(Get(context, "sessionId"))) problems.Add($"{where}: no context.sessionId (cookies not read?)");
            }
            if (Truthy(userId) && !isClient && name == "ai_user_action" && Truthy(user) && !Is(user, userId!)) problems.Add($"{where}: userId {Repr(user)}, expected {Repr(userId)}");
            if (system && name == "ai_response_received" && !isClient)
            {
                if (!Truthy(Get(props, "task_name"))) notes.Add($"{where}: system answer without task_name (a call outside any interaction or task?)");
                runs.Add(props);
            }
            if (isMcp)
            {
                var raw = McpEvents.Contains(name) ? RawMcp.Where(props.ContainsKey).ToList() : [];
                if (raw.Count > 0) problems.Add($"{where}: raw MCP payload keys {Repr(Sorted(raw))}");
                var mcpUserId = opts.Value("mcp-user-id");
                if (Truthy(mcpUserId) && !Truthy(user)) problems.Add($"{where}: no userId, expected {Repr(mcpUserId)} (identify not wired?)");
                else if (Truthy(mcpUserId) && !Is(user, mcpUserId!)) problems.Add($"{where}: userId {Repr(user)}, expected {Repr(mcpUserId)}");
                if (opts.Flag("mcp-anonymous") && Truthy(user)) problems.Add($"{where}: userId {Repr(user)} on an unauthenticated MCP server (expected none)");
                else if (opts.Flag("mcp-anonymous") && !Is(anon, "ai_system")) problems.Add($"{where}: anonymousId {Repr(anon)}, expected 'ai_system'");
                var server = Get(props, "server_name");
                if (opts.List("mcp-server").Count > 0 && !(server is string sn && opts.List("mcp-server").Contains(sn))) problems.Add($"{where}: server_name {Repr(server)} not in {Repr(opts.List("mcp-server"))}");
                if (Get(props, "argument_keys") is List<object?> keys && keys.Any(k => Is(k, "request_context")))
                {
                    if (RequestContextFields.Any(props.ContainsKey)) problems.Add($"{where}: request_context reached the tool (argument_keys)");
                    else notes.Add($"{where}: request_context in argument_keys (fine if tool declares it or request_context is off)");
                }
                var intent = Get(props, "intent");
                var allowed = new HashSet<string>(mcpIntents.GetValueOrDefault("") ?? []);
                if (server is string ss) allowed.UnionWith(mcpIntents.GetValueOrDefault(ss) ?? []);
                allowed.Add("other");
                if (opts.List("mcp-intent").Count > 0 && props.ContainsKey("intent") && !(intent is string it && allowed.Contains(it))) problems.Add($"{where}: intent {Repr(intent)} not in {Repr(server)}'s list");
                if (name == "mcp_client_seen") clientsSeen.Add(Tuple([Get(props, "server_name"), Get(props, "client_name"), Get(props, "oauth_client_id"), user]));
                if (name == "mcp_tool_called") toolCalls.Add(props);
                continue;
            }
            var iid = Key(Get(props, "interaction_id"));
            if (iid == null) continue;
            var paused = name == "ai_response_received" && Is(Get(props, "response_status"), "paused");
            var feedbackScope = Get(Obj(Get(props, "action_details")), "feedback_scope");
            var scoped = name == "ai_user_action" && new[] { "feedback_given", "feedback_retracted", "feedback_dismissed" }.Contains(Text(Get(props, "action_type"))) && (Is(feedbackScope, "conversation") || Is(feedbackScope, "feature"));
            if (!byInteraction.TryGetValue(iid, out var counter)) byInteraction[iid] = counter = [];
            counter.Add(name + (paused ? " (paused)" : scoped ? " (scoped)" : "") + (isClient ? " client" : " server"));
            var conversation = Key(Get(props, "conversation_id"));
            if (conversation != null)
            {
                if (!conversations.TryGetValue(iid, out var ids)) conversations[iid] = ids = [];
                ids.Add(conversation);
            }
            if (!scopes.TryGetValue(iid, out var scope)) scopes[iid] = scope = new() { ["feature"] = [], ["surface"] = [] };
            foreach (var k in new[] { "feature", "surface" }) if (Key(Get(props, k)) is string value) scope[k].Add(value);
            if (isDeclared) declared.Add(iid);
            if (name == "ai_user_action" && Get(props, "action_type") is string action) (isClient ? ActionsOf(iid).Client : ActionsOf(iid).Server).Add(action);
            foreach (var (field, server, browser) in new[] { ("surface", surfaces, clientSurfaces), ("feature", features, clientFeatures) })
            {
                var values = isClient ? browser : server;
                if (Truthy(Get(props, field)) && (isClient ? !values.ContainsKey(iid) : TurnEvents.Contains(name))) values[iid] = Get(props, field);
            }
            if (name == "ai_response_received" && !isClient && (!paused || !answers.ContainsKey(iid))) answers[iid] = props;
        }
        var hasClientCopies = byInteraction.Values.Any(c => At(c, "ai_response_received", "client") > 0 || At(c, "ai_user_prompt_created", "client") > 0);
        (string? Feature, string? Surface) TurnScope(string iid) => (Or(features.GetValueOrDefault(iid), clientFeatures.GetValueOrDefault(iid)) as string, Or(surfaces.GetValueOrDefault(iid), clientSurfaces.GetValueOrDefault(iid)) as string);
        var planned = new List<(string? Feature, string? Surface, string Action)>();
        foreach (var endpoint in opts.List("feedback-endpoint"))
        {
            var parts = endpoint.Split(':');
            planned.Add((parts.Length >= 3 ? Key(parts[^3]) : null, parts.Length >= 2 ? Key(parts[^2]) : null, parts[^1]));
        }
        var inferred = new Dictionary<(string?, string?), HashSet<string>>();
        foreach (var (iid, sides) in actions)
        {
            var scope = TurnScope(iid);
            if (!inferred.TryGetValue(scope, out var set)) inferred[scope] = set = [];
            set.UnionWith(sides.Server.Keys);
        }
        List<string> ServerActions(string iid)
        {
            var (feature, surface) = TurnScope(iid);
            return Sorted((inferred.GetValueOrDefault((feature, surface)) ?? []).Concat(planned.Where(p => (p.Feature == null || p.Feature == feature) && (p.Surface == null || p.Surface == surface)).Select(p => p.Action)).Distinct());
        }
        var clientScopes = opts.List("client-surface").Select(value =>
        {
            var colon = value.LastIndexOf(':');
            return (Feature: colon < 0 ? null : Key(value[..colon]), Surface: value[(colon + 1)..]);
        }).ToList();
        var runIds = runs.Select(r => Key(Get(r, "interaction_id"))).ToHashSet();
        void Gap(string line) => (opts.Flag("expect-joins") ? problems : notes).Add(line);
        foreach (var (iid, c) in byInteraction)
        {
            var shown = Math.Max(1, At(c, "ai_response_received", "server") + At(c, "ai_response_received (paused)", "server"));
            foreach (var side in new[] { "server", "client" })
            {
                var answered = At(c, "ai_response_received", side) + (side == "client" ? At(c, "ai_response_received (paused)", "client") : 0);
                var limit = side == "server" ? 1 : shown;
                if (answered > limit) problems.Add($"interaction {iid}: {answered} {side} ai_response_received (expected {(limit > 1 ? "at most " : "")}{limit})");
                var prompted = At(c, "ai_user_prompt_created", side);
                if (prompted > 1) problems.Add($"interaction {iid}: {prompted} {side} ai_user_prompt_created (expected at most 1)");
            }
            var serverPrompt = At(c, "ai_user_prompt_created", "server");
            var clientPrompt = At(c, "ai_user_prompt_created", "client");
            var serverAnswer = At(c, "ai_response_received", "server");
            var clientAnswer = At(c, "ai_response_received", "client");
            var clientResponses = clientAnswer + At(c, "ai_response_received (paused)", "client");
            var pausedAnswers = At(c, "ai_response_received (paused)", "server") + At(c, "ai_response_received (paused)", "client");
            var serverResponses = serverAnswer + At(c, "ai_response_received (paused)", "server");
            if (serverPrompt > 0 && serverResponses == 0) problems.Add($"interaction {iid}: server prompt without a server ai_response_received");
            var serverOnly = opts.List("client-surface").Count > 0 && surfaces.ContainsKey(iid) && !clientScopes.Any(p => Is(surfaces.GetValueOrDefault(iid), p.Surface) && (p.Feature == null || Is(features.GetValueOrDefault(iid), p.Feature)));
            var optOut = opts.List("client-opt-out");
            if ((hasClientCopies || opts.Flag("expect-joins")) && !runIds.Contains(iid) && !serverOnly)
            {
                if (clientPrompt > 0 && serverPrompt == 0) Gap($"interaction {iid}: client prompt with no server prompt (request never reached the SDK, or a different ID)");
                if (serverPrompt > 0 && clientPrompt == 0 && !optOut.Contains("client_prompt")) Gap($"interaction {iid}: server prompt with no client copy (browser copy not sent, or a different ID)");
                if (serverResponses > 0 && clientResponses == 0 && !optOut.Contains("client_response")) Gap($"interaction {iid}: server answer with no client copy (not shown, client left, or client event lost)");
                if (clientResponses > 0 && serverResponses == 0) Gap($"interaction {iid}: client answer with no server answer (request never reached the SDK, or a different ID)");
                foreach (var action in ServerActions(iid))
                {
                    var server = ActionsOf(iid).Server.CountOf(action);
                    var browser = ActionsOf(iid).Client.CountOf(action);
                    if (server > 0 && browser == 0 && !optOut.Contains("client_feedback")) Gap($"interaction {iid}: server ai_user_action {action} with no client copy (browser handler not wired?)");
                    else if (browser > 0 && server == 0 && !optOut.Contains("server_feedback")) Gap($"interaction {iid}: client ai_user_action {action} with no server copy (endpoint not wired, or a different ID)");
                    else if (server != browser && !optOut.Contains("client_feedback") && !optOut.Contains("server_feedback")) Gap($"interaction {iid}: {server} server and {browser} client ai_user_action {action} (one copy per side per click: one lost or sent twice)");
                }
            }
            if (optOut.Contains("client_prompt") && clientPrompt > 0) problems.Add($"interaction {iid}: client prompt copy sent, but the plan opts it out");
            if (optOut.Contains("client_response") && clientResponses > 0) problems.Add($"interaction {iid}: client answer copy sent, but the plan opts it out");
            if (optOut.Contains("client_feedback") && ServerActions(iid).Any(a => ActionsOf(iid).Client.CountOf(a) > 0)) problems.Add($"interaction {iid}: client feedback copy sent, but the plan opts it out");
            if (optOut.Contains("server_feedback") && ActionsOf(iid).Server.Count > 0) problems.Add($"interaction {iid}: server ai_user_action sent, but the plan opts it out (server_feedback)");
            foreach (var name in AnswerBound)
                if (At(c, name, "server") + At(c, name, "client") > 0 && serverAnswer + clientAnswer + pausedAnswers == 0) Gap($"interaction {iid}: {name} for an answer not in this capture");
            if (declared.CountOf(iid) > 0 && serverAnswer + clientAnswer + pausedAnswers == 0)
            {
                var others = c.Keys.Select(k => k[..k.LastIndexOf(' ')]).Where(n => !AiName(n));
                Gap($"interaction {iid}: declared tool event {Repr(Sorted(others))} for an answer not in this capture");
            }
            foreach (var k in new[] { "feature", "surface" }) if (scopes.TryGetValue(iid, out var scope) && scope[k].Count > 1) problems.Add($"interaction {iid}: several {k} values {Repr(Sorted(scope[k]))}");
            if (conversations.TryGetValue(iid, out var ids) && ids.Count > 1) problems.Add($"interaction {iid}: several conversation_id values {Repr(Sorted(ids))}");
        }
        foreach (var iid in opts.List("failed-interaction"))
        {
            var answer = answers.GetValueOrDefault(iid);
            var status = Get(answer ?? [], "response_status");
            if (answer == null) problems.Add($"failed interaction {iid}: no server ai_response_received");
            else if (!(status is string s && FailureStatuses.Contains(s))) problems.Add($"failed interaction {iid}: response_status {Repr(status)}, expected one of {Repr(FailureStatuses)}");
            else if (!Truthy(Get(answer, "error_type"))) problems.Add($"failed interaction {iid}: no error_type (end it with a status and error type)");
        }
        foreach (var r in runs)
        {
            var parent = Get(r, "parent_interaction_id");
            if (Truthy(parent) && !(Key(parent) is string id && byInteraction.ContainsKey(id))) notes.Add($"task {Text(Get(r, "task_name"))}: parent_interaction_id {Text(parent)} not in this capture");
            print("run: " + Repr(Pick(r, RunFields)));
        }
        foreach (var (seen, count) in clientsSeen) if (count > 1) notes.Add($"mcp_client_seen {seen}: {count} times in one window (several processes, or a restart?)");
        foreach (var t in toolCalls)
        {
            var iid = Key(Get(t, "interaction_id"));
            print($"mcp call: {Repr(Pick(t, McpCallFields))} {(iid != null && answers.ContainsKey(iid) ? "joined" : "")}");
        }
        if (toolCalls.Count > 0) print($"mcp client_name: on {toolCalls.Count(t => Truthy(Get(t, "client_name")))} of {toolCalls.Count} tool calls");
        foreach (var name in opts.List("expect-legacy")) if (legacy.CountOf(name) == 0) problems.Add($"legacy event {name} was not sent (it must keep sending during migration)");
        foreach (var name in opts.List("absent")) if (legacy.CountOf(name) > 0) problems.Add($"legacy {name} sent {legacy.CountOf(name)} times; its switch is off");
        var sdkEvents = events.Count(m => IsSdkName(Get(Wrapper(m), "name")));
        if (opts.Flag("no-ai-events") && sdkEvents > 0) problems.Add($"{sdkEvents} AI SDK events sent with the AI events switch off");
        if (opts.Flag("no-ai-events") && browserEvents > 0) problems.Add($"{browserEvents} browser AI events sent with the AI events switch off (trackAi not gated on it)");
        if (opts.Flag("expect-joins") && !opts.Flag("no-ai-events") && answers.Count == 0) problems.Add("no server ai_response_received captured (--expect-joins needs the server side)");
        if (!opts.Flag("no-ai-events") && sdkEvents == 0 && browserEvents == 0) problems.Add("no AI events captured (recorder not wired, or the AI events switch is off)");
        var sdks = new Counter();
        foreach (var m in events) if (!Is(Get(Obj(Get(m, "properties")), "source"), "client") && Wrapper(m).Count > 0) sdks.Add(Repr(Get(Wrapper(m), "name")));
        print("events: " + names.Repr());
        print("legacy or other events (no wrapperLibrary): " + legacy.Repr());
        print("sdks: {" + string.Join(", ", sdks.Select(p => $"{p.Key}: {p.Value}")) + "}");
        print($"interactions: {byInteraction.Count}");
        foreach (var n in notes) print("note: " + n);
        foreach (var p in problems) print("FAIL: " + p);
        print("RESULT: " + (problems.Count > 0 ? "FAIL" : "PASS"));
        return problems.Count > 0 ? 1 : 0;
    }
}
