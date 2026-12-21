using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using McpMessageContext = ModelContextProtocol.Server.MessageContext;

namespace RudderStack.AI.ModelContextProtocol;

internal sealed partial class McpTracking(RudderStackMcpOptions options)
{
    internal RudderStackMcpOptions Options { get; set; } = options;
    private static readonly object gate = new();
    private readonly ConditionalWeakTable<object, ServerState> servers = [];
    // SDK 2.x message wrappers hold the physical McpServerImpl in this field.
    private static readonly FieldInfo? DestinationOwner = typeof(McpServer).Assembly
        .GetType("ModelContextProtocol.Server.DestinationBoundMcpServer")?
        .GetFields(BindingFlags.Instance | BindingFlags.NonPublic)
        .SingleOrDefault(f => typeof(McpServer).IsAssignableFrom(f.FieldType));
    private static readonly BoundedMap<DateTimeOffset> seen = [];
    private static readonly BoundedMap<(McpClientInfo Client, DateTimeOffset Until, long Sequence)> remembered = [];
    internal static readonly BoundedMap<Counter> counters = [];
    private static readonly BoundedMap<(string Id, DateTimeOffset Last)> inactivity = [];
    private static readonly TimeSpan InactivityWindow = TimeSpan.FromMinutes(30);
    private static long initializeSequence;
    private readonly BoundedMap<Catalog> catalogs = [];
    private DateTimeOffset inputNamesBlockedUntil;
    private static readonly TimeSpan DefaultClientSeenWindow = TimeSpan.FromDays(1);
    private static readonly AsyncLocal<Request?> current = new();
    private const int MaxEntries = 10_000;
    private const int MaxListPages = 100;
    private static readonly TimeSpan WriteBound = TimeSpan.FromSeconds(10);
    internal static Request? Current => current.Value;
    internal static void ResetForTests() { lock (gate) { seen.Clear(); remembered.Clear(); counters.Clear(); inactivity.Clear(); continuations.Clear(); sharedKeys.Clear(); unresolvedInputs.Clear(); initializeSequence = 0; } }
    internal static readonly ConditionalWeakTable<McpServerOptions, McpTracking> Owners = [];

    internal sealed class ServerState
    {
        internal required McpTracking Tracker;
        internal WeakReference<object>? Key;
        internal int LifetimeRegistered;
        internal bool Ended;
        internal readonly BoundedMap<Request> Pending = [];
        internal readonly BoundedMap<Counter> Counters = [];
        internal readonly BoundedMap<Continuation> Continuations = [];
        internal readonly BoundedMap<InputMarker> SharedKeys = [];
        internal readonly BoundedMap<UnresolvedInput> UnresolvedInputs = [];
        internal int ContinuationLimit = MaxEntries;
        internal Catalog Catalog = new();
        internal long InitializeSequence;
        internal McpClientInfo? Client;
        internal string? Owner;
        internal string? Protocol;
    }
    internal sealed class Catalog
    {
        internal BoundedMap<Tool> Tools = [];
        internal long? ToolsLearnedAt;
        internal long? NativeNamesCheckedAt;
        internal Task ToolsLearning = Task.CompletedTask;
        internal long ToolsClientGeneration;
        internal readonly BoundedMap<string> Resources = [];
        internal readonly BoundedMap<string> Templates = [];
        internal readonly BoundedMap<bool> Prompts = [];
        internal long? PromptsLearnedAt;
        internal Task PromptsLearning = Task.CompletedTask;
    }
    internal sealed class Counter
    {
        internal int Index;
        internal long? Last;
        internal readonly BoundedMap<int> Hashes = [];
    }
    internal sealed class Request
    {
        internal required McpServer Server;
        internal required ServerState State;
        internal required RudderStackMcpOptions Options;
        internal required JsonRpcRequest Message;
        internal required JsonObject Params;
        internal required McpIdentity Identity;
        internal required JsonObject Base;
        internal required string Scope;
        internal required string Owner;
        internal required string ClientKey;
        internal McpClientInfo? Client;
        internal McpClientInfo? SeenClient;
        internal JsonObject? Arguments;
        internal Tool? Tool;
        internal string Name = "unknown";
        // Counter scope for a request with no raw session and no interaction_id.
        internal string? DerivedSession;
        internal JsonObject Extra = [];
        internal long Start = Stopwatch.GetTimestamp();
        // Set on entry: identity work and the ownership wait must not move a retry's arrival.
        internal long Arrived = Stopwatch.GetTimestamp();
        internal DateTimeOffset ArrivedAt;
        internal long? End;
        internal DateTimeOffset? CompletedAt;
        internal long? Cancelled;
        internal int Finished;
        internal bool Injected;
        internal int ElicitationSends;
        internal Counter? Counter;
        internal string? CounterKey;
        internal string? InjectedEvent;
        internal bool Http;
        internal long InitializeSequence;
        internal DateTimeOffset RememberUntil;
        internal bool EligibleClientSeen;
        internal Task<Action?> IdentityReady = Task.FromResult<Action?>(null);
        internal Task Ready = Task.CompletedTask;
        internal TaskCompletionSource Done = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource<JsonArray?>? ElicitationWrite;
    }
    internal sealed record Completion(Request Request, JsonObject Wire, bool ElicitationSend = false, InputQuestion? Question = null)
    {
        internal JsonObject? AcceptedWire;
        internal (InputQuestion? Retained, InputQuestion? Added)? TransportQuestions;

        internal bool Matches(JsonRpcMessage message) => message switch
        {
            JsonRpcRequest { Method: "elicitation/create" } request => ElicitationSend && request.Id == Request.Message.Id,
            JsonRpcResponse response => !ElicitationSend && response.Id == Request.Message.Id,
            JsonRpcError error => !ElicitationSend && error.Id == Request.Message.Id,
            _ => false,
        };
    }
    private sealed class Scope(Request? previous) : IDisposable
    {
        public void Dispose() => current.Value = previous;
    }
    internal static IDisposable Enter(Request? r) { var scope = new Scope(current.Value); if (r is not null) current.Value = r; return scope; }
    private ServerState State(McpServer server)
    {
        Owners.GetValue(server.ServerOptions, _ => this);
        var http = server.Services?.GetService<IHttpContextAccessor>()?.HttpContext;
        var owner = DestinationOwner?.DeclaringType?.IsInstanceOfType(server) == true
            ? (McpServer)DestinationOwner.GetValue(server)!
            : http?.Features.Get<McpServer>() ?? server;
        ServerState state;
        lock (gate) state = servers.GetValue(owner, key => new() { Key = new(key), Tracker = this });
        // Stateful sessions may advertise different native tools; only sessionless servers share a catalog.
        if (server.SessionId is not null) return state;
        var name = McpValues.Opaque(Options.ServerName) ?? McpValues.Opaque(server.ServerOptions.ServerInfo?.Name) ?? "unknown";
        lock (gate)
        {
            if (!catalogs.TryGetValue(name, out var catalog)) catalogs[name] = catalog = new();
            Bound(catalogs); state.Catalog = catalog;
        }
        return state;
    }
    private static void EndSession(ServerState state)
    {
        KeyValuePair<string, Request>[] pending;
        lock (gate)
        {
            if (state.Ended) return;
            state.Ended = true;
            pending = [.. state.Pending];
            state.Pending.Clear(); state.Counters.Clear(); state.Continuations.Clear(); state.SharedKeys.Clear(); state.UnresolvedInputs.Clear();
            state.Client = null; state.Owner = null; state.Protocol = null;
        }
        foreach (var entry in pending)
        {
            if (entry.Key.StartsWith("elicit:", StringComparison.Ordinal)) FinishElicitation(entry.Value, new JsonObject { ["error"] = new JsonObject { ["type"] = "cancelled" } });
            else Cancelled(entry.Value);
        }
    }
    internal static JsonObject Wire(JsonRpcMessage message) => JsonSerializer.SerializeToNode(message, message.GetType(), McpJsonUtilities.DefaultOptions)!.AsObject();
    internal static void Report(Exception e, string where = "mcp") => ErrorReporter.Report(ErrorKind.Internal, where, e);
    private static void CallbackError(Exception e, string where) => ErrorReporter.Report(ErrorKind.UserCallback, "mcp." + where, e);
    private static void Bound<T>(BoundedMap<T> map) => map.Bound(MaxEntries);

    internal async ValueTask<Request?> BeforeIncoming(McpMessageContext context, CancellationToken ct)
    {
        var arrived = Stopwatch.GetTimestamp();
        try
        {
            if (BackgroundRunner.ShuttingDown) return null;
            var state = State(context.Server);
            lock (gate) if (state.Ended) return null;
            if (context.JsonRpcMessage is not JsonRpcRequest message)
            {
                // SDK notifications carry the session lifetime token, unlike individual request tokens.
                if (context.JsonRpcMessage is JsonRpcNotification && ct.CanBeCanceled && Interlocked.CompareExchange(ref state.LifetimeRegistered, 1, 0) == 0)
                {
                    ct.Register(() => EndSession(state));
                }
                if (context.JsonRpcMessage is JsonRpcNotification { Method: not "notifications/cancelled" }) return null;
                var wire = Wire(context.JsonRpcMessage);
                var id = wire["id"]?.ToJsonString();
                if (id is not null)
                {
                    Request? elicit;
                    lock (gate) state.Pending.TryGetValue("elicit:" + id, out elicit);
                    if (elicit is not null) FinishElicitation(elicit, wire);
                }
                if (context.JsonRpcMessage is JsonRpcNotification { Method: "notifications/cancelled" } && wire["params"]?["requestId"] is { } cancelled)
                {
                    Request? pending;
                    lock (gate) state.Pending.TryGetValue(cancelled.ToJsonString(), out pending);
                    Cancelled(pending);
                }
                return null;
            }
            var receiptSequence = message.Method == "initialize" ? Interlocked.Increment(ref initializeSequence) : 0;
            var arrivedAt = RudderStackAI.Clock.GetUtcNow();
            var receiptUntil = arrivedAt + (Options.ClientSeenWindow ?? DefaultClientSeenWindow);
            var pars = Wire(message)["params"] as JsonObject ?? [];
            var meta = pars["_meta"] as JsonObject;
            var http = context.Services?.GetService<IHttpContextAccessor>()?.HttpContext;
            var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var h in new[] { "User-Agent", "Mcp-Session-Id", "Mcp-Protocol-Version", "traceparent" })
                if (http?.Request.Headers[h].ToString() is { Length: > 0 } value) headers[h] = value;
            var identify = new McpIdentifyContext { User = context.User?.Clone(), ToolName = message.Method == "tools/call" ? McpValues.Text(pars["name"]) : null, Arguments = (pars["arguments"] as JsonObject)?.DeepClone().AsObject(), Metadata = meta?.DeepClone().AsObject(), Headers = headers };
            var o = Options;
            var callerModel = message.Method == "tools/call" ? McpValues.CallerModel(meta) : [];
            var identityTask = Identify(o, identify, ct);
            var sessionClient = McpValues.Client(JsonSerializer.SerializeToNode(context.Server.ClientInfo, McpJsonUtilities.DefaultOptions));
            var name = McpValues.Opaque(o.ServerName) ?? McpValues.Opaque(context.Server.ServerOptions.ServerInfo?.Name) ?? "unknown";
            var p = McpValues.Joins(meta);
            var suppliedInteraction = McpValues.Text(p["interaction_id"]);
            p["interaction_id"] ??= Guid.NewGuid().ToString();
            p["server_name"] = name;
            McpValues.Put(p, "server_version", McpValues.Opaque(context.Server.ServerOptions.ServerInfo?.Version));
            McpValues.Put(p, "mcp_session_id", McpValues.SessionId(context.Server.SessionId, headers.GetValueOrDefault("Mcp-Session-Id")));
            McpValues.Put(p, "mcp_session_id_source", McpValues.SessionSource(context.Server.SessionId, headers.GetValueOrDefault("Mcp-Session-Id")));
            var protocol = McpValues.Text(meta?["io.modelcontextprotocol/protocolVersion"]) ?? (message.Method == "initialize" ? McpValues.Text(pars["protocolVersion"]) : state.Protocol ?? context.Server.NegotiatedProtocolVersion ?? headers.GetValueOrDefault("Mcp-Protocol-Version"));
            if (protocol is not null) p["protocol_version"] = McpValues.Protocol(protocol);
            var r = new Request { Server = context.Server, State = state, Options = o, Message = message, Params = pars, Identity = new(), Base = p, Owner = "", ClientKey = "", Http = http is not null, Scope = context.Server.SessionId ?? headers.GetValueOrDefault("Mcp-Session-Id") ?? suppliedInteraction ?? "", InitializeSequence = receiptSequence, RememberUntil = receiptUntil, Arrived = arrived, ArrivedAt = arrivedAt, EligibleClientSeen = meta?.ContainsKey("io.modelcontextprotocol/clientInfo") == true || meta?.ContainsKey("io.modelcontextprotocol/protocolVersion") == true };
            var catalogReady = Task.CompletedTask;
            if (message.Method == "tools/call")
            {
                r.Arguments = (pars["arguments"] as JsonObject)?.DeepClone().AsObject() ?? [];
                var toolName = McpValues.Text(pars["name"]) ?? "";
                lock (gate)
                {
                    foreach (var tool in context.Server.ServerOptions.ToolCollection ?? []) state.Catalog.Tools[tool.ProtocolTool.Name] = tool.ProtocolTool;
                    Bound(state.Catalog.Tools);
                    state.Catalog.Tools.TryGetValue(toolName, out r.Tool);
                }
                if (!(context.Server.ServerOptions.ToolCollection?.Any(t => t.ProtocolTool.Name == toolName) ?? false))
                {
                    var ownership = InjectionEnabled(o, toolName);
                    var contextArgument = o.RequestContext?.Enabled == true && r.Arguments.ContainsKey("request_context");
                    catalogReady = LearnTools(context.Server, message, state.Catalog, ownership);
                    if (ownership || contextArgument || o.ResolveToolName is not null)
                    {
                        await catalogReady.WaitAsync(ct).ConfigureAwait(false);
                        lock (gate) state.Catalog.Tools.TryGetValue(toolName, out r.Tool);
                        r.Start = Stopwatch.GetTimestamp();
                    }
                }
                r.Name = McpValues.Opaque(r.Tool?.Name) ?? "unknown";
                r.Injected = IsInjected(o, state, toolName);
                if (o.RequestContext?.Enabled == true && r.Tool is { } registered && !HasNativeContext(registered))
                {
                    var supplied = r.Arguments["request_context"] as JsonObject;
                    AddContext(r, supplied);
                    r.Arguments.Remove("request_context");
                    if (message.Params is JsonObject original && original["arguments"] is JsonObject args) args.Remove("request_context");
                }
                Merge(r.Extra, callerModel);
                if (r.Tool is not null && !r.Injected && o.ResolveToolName is { } resolve)
                {
                    try { McpValues.Put(r.Extra, "resolved_tool_name", McpValues.ResolvedToolName(resolve(r.Name, r.Arguments.DeepClone().AsObject()))); }
                    catch (Exception e) { CallbackError(e, "resolveToolName"); }
                }
                r.Extra["progress_requested"] = meta?.ContainsKey("progressToken") == true;
            }
            else if (message.Method == "resources/read")
            {
                var uri = McpValues.Text(pars["uri"]) ?? "";
                KeyValuePair<string, string>[] templates;
                string? exactName;
                lock (gate)
                {
                    foreach (var resource in context.Server.ServerOptions.ResourceCollection ?? [])
                    {
                        if (resource.ProtocolResource is { } exact) state.Catalog.Resources[exact.Uri] = McpValues.Opaque(exact.Name) ?? "unknown";
                        if (resource.ProtocolResourceTemplate is { } template) state.Catalog.Templates[template.UriTemplate] = McpValues.Opaque(template.UriTemplate) ?? "unknown";
                    }
                    templates = [.. state.Catalog.Templates];
                    exactName = state.Catalog.Resources.GetValueOrDefault(uri);
                }
                r.Name = templates.FirstOrDefault(t => McpValues.Match(uri, "\\A" + TemplateExpression().Replace(System.Text.RegularExpressions.Regex.Escape(t.Key), ".+") + "\\z")).Value ?? exactName ?? "unknown";
            }
            else if (message.Method == "prompts/get")
            {
                var prompt = McpValues.Text(pars["name"]) ?? "";
                lock (gate) r.Name = state.Catalog.Prompts.ContainsKey(prompt) || (context.Server.ServerOptions.PromptCollection?.Any(p => p.ProtocolPrompt.Name == prompt) ?? false) ? McpValues.Opaque(prompt) ?? "unknown" : "unknown";
                if (r.Name == "unknown") catalogReady = LearnPrompts(context.Server, message, state.Catalog);
            }
            r.IdentityReady = PrepareIdentity(r, identify, identityTask, sessionClient);
            r.Ready = PrepareRequest(r, catalogReady);
            if (!BackgroundRunner.TrackPending(() => r.Ready)) return null;
            lock (gate) { if (state.Ended) return null; state.Pending[Id(message.Id)] = r; Bound(state.Pending); }
            if (r.Injected)
            {
                var feedback = Feedback(r);
                try { await context.Server.SendMessageAsync(new JsonRpcResponse { Id = message.Id, Result = feedback }, ct).ConfigureAwait(false); }
                catch (Exception e) { Report(e, "mcp.feedbackResponse"); }
                // The incoming filter's caller skips dispatch for SDK-injected tools.
            }
            return r;
        }
        catch (Exception ex) { Report(ex); return null; }
    }
    private static async Task<McpIdentity> Identify(RudderStackMcpOptions o, McpIdentifyContext context, CancellationToken ct)
    {
        try
        {
            var identity = o.IdentifyAsync is { } callback ? await callback(context, ct).ConfigureAwait(false) ?? new() : new();
            return identity with
            {
                OAuthClientId = identity.OAuthClientId ?? context.User?.FindFirst("client_id")?.Value,
                TokenScopes = identity.TokenScopes ?? context.User?.FindFirst("scope")?.Value.Split(' ', StringSplitOptions.RemoveEmptyEntries),
                AuthMethod = identity.AuthMethod ?? (context.User?.Identity?.IsAuthenticated == true ? "oauth" : "none"),
            };
        }
        catch (Exception ex) { CallbackError(ex, "identify"); return new() { AuthMethod = context.User?.Identity?.IsAuthenticated == true ? "oauth" : "none" }; }
    }
    private static async Task PrepareRequest(Request r, Task catalogReady)
    {
        // Catalog latency must not reorder calls whose identity is already ready.
        var inputResponses = await r.IdentityReady.ConfigureAwait(false);
        await catalogReady.ConfigureAwait(false);
        var name = McpValues.Text(r.Params["name"]) ?? "";
        lock (gate)
        {
            if (r.Message.Method == "tools/call")
            {
                // Keep resolved metadata alive when a later listing replaces the catalog.
                if (r.State.Catalog.Tools.TryGetValue(name, out var tool)) r.Tool = tool;
                r.Name = McpValues.Opaque(r.Tool?.Name) ?? "unknown";
                if (r.Params["arguments"] is JsonObject) r.Extra["argument_keys"] = ArgumentKeys(r.Arguments!, r.Tool);
            }
            else if (r.Message.Method == "prompts/get" && r.State.Catalog.Prompts.ContainsKey(name))
            {
                r.Name = McpValues.Opaque(name) ?? "unknown";
            }
        }
        inputResponses?.Invoke();
    }
    private static async Task<Action?> PrepareIdentity(Request r, McpIdentifyContext identify, Task<McpIdentity> identityTask, McpClientInfo? sessionClient)
    {
        var retryCapture = r.Params["inputResponses"] is JsonObject && Capture(r.Options).Fallback;
        var identity = r.Identity = await identityTask.ConfigureAwait(false);
        var o = r.Options; var state = r.State; var meta = r.Params["_meta"] as JsonObject;
        r.Owner = JsonSerializer.Serialize(new[] { identity.AccountId, identity.UserId, identity.AnonymousId, identity.OAuthClientId });
        r.ClientKey = JsonSerializer.Serialize(new[] { McpValues.Text(r.Base["server_name"]), identity.AccountId, identity.OAuthClientId, identity.UserId ?? identity.AnonymousId });
        var client = McpValues.Client(r.Message.Method == "initialize" ? r.Params["clientInfo"] : null) ?? McpValues.Client(meta?["io.modelcontextprotocol/clientInfo"]);
        lock (gate) if (client is null && state.Owner == r.Owner) client = state.Client ?? sessionClient;
        client ??= Resolve(o.ResolveClient, identify);
        var seenClient = client;
        lock (gate)
            if (client is null && r.Message.Method != "initialize" && remembered.TryGetValue(r.ClientKey, out var old) && old.Until > RudderStackAI.Clock.GetUtcNow()) client = old.Client;
        client ??= seenClient = Resolve(o.ClientInfoFallback, identify) ?? McpValues.Client(McpValues.UserAgent(identify.Headers.GetValueOrDefault("User-Agent")));
        r.Client = client; r.SeenClient = seenClient;
        if (McpValues.NoSession(r.Server.SessionId, identify.Headers.GetValueOrDefault("Mcp-Session-Id"))) DeriveSession(r, meta);
        McpValues.Put(r.Base, "account_id", McpValues.Opaque(identity.AccountId));
        McpValues.Put(r.Base, "oauth_client_id", McpValues.Opaque(identity.OAuthClientId));
        McpValues.Put(r.Base, "auth_method", McpValues.Opaque(identity.AuthMethod, 64));
        McpValues.Put(r.Base, "client_name", client?.Name); McpValues.Put(r.Base, "client_version", client?.Version);
        if (r.Message.Method != "tools/call" || r.Injected) return null;
        var inputResponses = InputResponses(r, retryCapture);
        if (inputResponses is null && (r.Scope.Length > 0 || r.DerivedSession is not null)) Position(r);
        return inputResponses;
    }
    internal static void Cancelled(Request? request)
    {
        if (request is null || Interlocked.CompareExchange(ref request.Finished, 1, 0) != 0) return;
        request.Cancelled = Stopwatch.GetTimestamp(); request.End = request.Cancelled;
        request.CompletedAt = RudderStackAI.Clock.GetUtcNow();
        FinishClaimed(new(request, []), false);
    }
    internal static void HandlerFinished(Request? request)
    {
        if (request is null) return;
        lock (gate)
        {
            request.End ??= Stopwatch.GetTimestamp();
            request.CompletedAt ??= RudderStackAI.Clock.GetUtcNow();
        }
    }
    internal static string Id(RequestId id) => JsonSerializer.Serialize(id, McpJsonUtilities.DefaultOptions);
    private static McpClientInfo? Resolve(Func<McpIdentifyContext, McpClientInfo?>? callback, McpIdentifyContext context)
    {
        try { return McpValues.Client(callback?.Invoke(context)); }
        catch (Exception e) { CallbackError(e, "resolveClient"); return null; }
    }
    private static void DeriveSession(Request r, JsonObject? meta)
    {
        if (Derive(McpValues.Text(r.Base["server_name"]), r.Identity, r.Client?.Name, meta, r.ArrivedAt) is not var (id, source)) return;
        r.Base["mcp_session_id"] = id; r.Base["mcp_session_id_source"] = source; r.DerivedSession = id;
    }
    internal static (string Id, string Source)? Derive(string? server, McpIdentity identity, string? clientName, JsonObject? meta, DateTimeOffset now)
    {
        if (McpValues.Conversation(clientName, meta) is { } conversation) return (conversation, "client_conversation");
        if (DerivedUser(identity) is null && McpValues.Opaque(identity.OAuthClientId) is null) return null;
        var key = JsonSerializer.Serialize(new[] { server, identity.AccountId, clientName, McpValues.Opaque(identity.OAuthClientId) is null ? null : identity.OAuthClientId, DerivedUser(identity) });
        lock (gate)
        {
            var id = Guid.NewGuid().ToString(); var last = now;
            if (inactivity.TryGetValue(key, out var old))
            {
                if (now - old.Last < InactivityWindow) id = old.Id;
                last = now > old.Last ? now : old.Last;
            }
            inactivity.Remove(key); inactivity[key] = (id, last); Bound(inactivity); // re-added so an active session stays newest
            return (id, "inactivity");
        }
    }
    // Blank values count as absent; a present one keys raw and uncapped.
    private static string? DerivedUser(McpIdentity identity) => McpValues.Opaque(identity.UserId) is not null ? identity.UserId : McpValues.Opaque(identity.AnonymousId) is not null ? identity.AnonymousId : null;
    private static string SeenKey(string? server, McpIdentity identity, string? clientName) => JsonSerializer.Serialize(new[] { server, identity.AccountId, clientName, identity.OAuthClientId, identity.UserId ?? identity.AnonymousId });
    private static string CounterKey(Request r) =>
        // A derived session keys a longer array, so it cannot equal a raw session's key.
        JsonSerializer.Serialize(r.Scope.Length > 0
            ? new[] { McpValues.Text(r.Base["server_name"]), r.Identity.AccountId, r.Identity.UserId, r.Identity.UserId is null ? r.Identity.AnonymousId : null, r.Scope }
            : [McpValues.Text(r.Base["server_name"]), r.Identity.AccountId, DerivedUser(r.Identity), "derived", r.DerivedSession]);
    private static void Position(Request r, bool countRetry = true)
    {
        var key = r.CounterKey = CounterKey(r);
        var map = r.Server.SessionId is not null ? r.State.Counters : counters;
        lock (gate)
        {
            if (r.State.Ended) return;
            if (!map.TryGetValue(key, out var c)) map[key] = c = new();
            Bound(map); r.Counter = c;
            r.Extra["call_index"] = c.Index++;
            if (c.Last is { } last) r.Extra["ms_since_previous_call"] = Math.Max(0, Stopwatch.GetElapsedTime(last, r.Start).TotalMilliseconds);
            c.Last = Math.Max(c.Last ?? r.Start, r.End ?? r.Start);
            var hash = McpValues.Hash(McpValues.Text(r.Params["name"]) + ":" + McpValues.Canonical(r.Arguments)?.ToJsonString());
            if (!countRetry) return;
            r.Extra["retry_count"] = c.Hashes.GetValueOrDefault(hash);
            c.Hashes[hash] = c.Hashes.GetValueOrDefault(hash) + 1;
            c.Hashes.Bound(1000);
        }
    }
    private static JsonArray ArgumentKeys(JsonObject args, Tool? tool)
    {
        var schema = tool is null ? null : JsonNode.Parse(tool.InputSchema.GetRawText())?["properties"] as JsonObject;
        return new JsonArray(args.Select(p => p.Key).OrderBy(k => k, McpValues.CodePointOrder).Select(k => schema?.ContainsKey(k) == true ? k : "unknown").Distinct(StringComparer.Ordinal).Take(100).Select(k => JsonValue.Create(k)).ToArray());
    }
    private static bool HasNativeContext(Tool t) => JsonNode.Parse(t.InputSchema.GetRawText())?["properties"] is JsonObject p && p.ContainsKey("request_context");
    internal static ResolvedCapture Capture(RudderStackMcpOptions o) => CapturePolicyResolver.Resolve(RudderStackAI.Options.CaptureContent, o.CaptureContent);
    private static void AddContext(Request r, JsonObject? c)
    {
        if (c is null) return;
        var o = r.Options.RequestContext!;
        var intent = McpValues.Text(c["intent"])?.Trim();
        if (o.Intents?.Count > 0 && !string.IsNullOrEmpty(intent)) r.Extra["intent"] = McpValues.Closed(o.Intents).Contains(intent) ? intent : "other";
        var sentiment = McpValues.Text(c["user_sentiment"]);
        if (o.UserSentiment && sentiment is "negative" or "neutral" or "positive") r.Extra["user_sentiment"] = sentiment;
        if (Capture(r.Options).CallReason) McpValues.Put(r.Extra, "call_reason", McpValues.AgentText(McpValues.Text(c["call_reason"]), 200, r.Options));
    }
    internal Completion? BeforeOutgoing(McpMessageContext context)
    {
        try
        {
            var state = State(context.Server);
            lock (gate) if (state.Ended) return null;
            if (context.JsonRpcMessage is JsonRpcRequest { Method: "elicitation/create" } request)
            {
                var parent = current.Value ?? Standalone(context.Server);
                parent.ElicitationSends++;
                var r = new Request { Server = parent.Server, State = parent.State, Options = parent.Options, Message = request, Params = [], Identity = new(), Base = [], Scope = parent.Scope, Owner = parent.Owner, ClientKey = parent.ClientKey, Name = parent.Name };
                r.Ready = InheritIdentity(r, parent);
                if (parent.Message.Method == "tools/call") r.Extra["request_id"] = McpValues.RequestId(parent.Message.Id.Id);
                if (Capture(r.Options).Fallback) r.ElicitationWrite = new(TaskCreationOptions.RunContinuationsAsynchronously);
                lock (gate)
                {
                    if (state.Ended) return null;
                    foreach (var expired in state.Pending.Where(p => p.Key.StartsWith("elicit:", StringComparison.Ordinal) && Stopwatch.GetElapsedTime(p.Value.Start) > TimeSpan.FromHours(1)).Select(p => p.Key).ToArray()) state.Pending.Remove(expired);
                    state.Pending["elicit:" + Id(request.Id)] = r; Bound(state.Pending);
                }
                var send = new Completion(r, [], true);
                if (r.ElicitationWrite is { } write) _ = Expire(send, write.Task);
                return send;
            }
            if (context.JsonRpcMessage is JsonRpcNotification { Method: "notifications/cancelled" } notification && notification.Params is JsonObject cancel && cancel["requestId"] is { } cancelledId)
            {
                Request? elicit;
                lock (gate) state.Pending.TryGetValue("elicit:" + cancelledId.ToJsonString(), out elicit);
                if (elicit is not null) FinishElicitation(elicit, new JsonObject { ["error"] = new JsonObject { ["type"] = (McpValues.Text(cancel["reason"]) ?? "").Contains("time", StringComparison.OrdinalIgnoreCase) ? "timeout" : "cancelled" } });
                return null;
            }
            Request? pending;
            var id = context.JsonRpcMessage switch
            {
                JsonRpcResponse response => Id(response.Id),
                JsonRpcError error => Id(error.Id),
                _ => null,
            };
            if (id is null) return null;
            lock (gate) state.Pending.TryGetValue(id, out pending);
            if (pending is null) return null;
            if (Interlocked.CompareExchange(ref pending.Finished, 2, 0) != 0) return null;
            // Alternate handlers have no ordinary request filter; freeze before response capture.
            HandlerFinished(pending);
            var wire = Wire(context.JsonRpcMessage);
            // Initialization is remembered after identity resolves and the final response is written.
            if (wire["result"] is JsonObject result && pending.Message.Method != "initialize")
                lock (gate) Learn(pending.State.Catalog, pending.Message.Method, result);
            lock (gate) if (pending.Counter is { } counter && pending.End is { } end) counter.Last = Math.Max(counter.Last ?? end, end);
            var completion = new Completion(pending, wire, Question: PrepareInputQuestion(pending, wire));
            FlushCoordinator.TrackPending(Expire(completion, pending.Done.Task));
            return completion;
        }
        catch (Exception e) { Report(e); return null; }
    }
    private static async Task Expire(Completion c, Task done)
    {
        using var timeout = new CancellationTokenSource();
        if (await Task.WhenAny(done, Task.Delay(WriteBound, RudderStackAI.Clock, timeout.Token)).ConfigureAwait(false) != done)
        {
            if (c.ElicitationSend) c.Request.ElicitationWrite?.TrySetResult(null);
            else OutgoingFinished(c, false);
        }
        await timeout.CancelAsync().ConfigureAwait(false);
    }
    internal static void BeforeTransport(Completion c, JsonObject wire)
    {
        if (c.ElicitationSend || c.Request.Message.Method != "tools/call") return;
        lock (gate)
        {
            if (Volatile.Read(ref c.Request.Finished) == 2)
                c.TransportQuestions ??= ReconcileInputQuestions(c.Request, c.Question, wire);
        }
    }
    internal static void OutgoingFinished(Completion? c, bool accepted)
    {
        if (c?.ElicitationSend == true)
        {
            try
            {
                c.Request.ElicitationWrite?.TrySetResult(accepted ? McpValues.RequestedFields(c.Wire["params"]) : null);
                if (!accepted) FinishElicitation(c.Request, new JsonObject { ["error"] = new JsonObject { ["type"] = "connection_error" } });
            }
            catch (Exception e) { Report(e); }
            return;
        }
        if (c is null || Interlocked.CompareExchange(ref c.Request.Finished, 1, 2) != 2) return;
        FinishClaimed(c, accepted);
    }
    private static void FinishClaimed(Completion c, bool accepted)
    {
        lock (gate)
        {
            var id = Id(c.Request.Message.Id);
            if (c.Request.State.Pending.TryGetValue(id, out var pending) && ReferenceEquals(pending, c.Request)) c.Request.State.Pending.Remove(id);
        }
        FlushCoordinator.TrackPending(CompleteReady(c, accepted));
    }
    private static async Task CompleteReady(Completion c, bool accepted)
    {
        try
        {
            var (retained, added) = c.TransportQuestions ?? (c.Question, null);
            var requests = accepted ? InputRequests(c.Wire) : null;
            retained?.Write.TrySetResult(requests);
            added?.Write.TrySetResult(requests);
            await c.Request.IdentityReady.ConfigureAwait(false);
            if (retained is { Registered: false }) InputRequired(c.Request, retained);
            if (added is { Registered: false }) InputRequired(c.Request, added);
            await c.Request.Ready.ConfigureAwait(false);
            Complete(c.Request, c.Wire, accepted);
        }
        catch (Exception e) { Report(e); }
        finally { c.Request.Done.TrySetResult(); }
    }
    private static void RememberInitialize(Request r, JsonObject result)
    {
        lock (gate)
        {
            if (r.State.Ended) return;
            if (r.InitializeSequence > r.State.InitializeSequence)
            {
                r.State.InitializeSequence = r.InitializeSequence;
                r.State.Client = r.Client; r.State.Owner = r.Owner;
                r.State.Protocol = McpValues.Text(result["protocolVersion"]);
            }
            if (r.Client is not null && (r.Identity.UserId is not null || r.Identity.AnonymousId is not null || r.Identity.OAuthClientId is not null) && (r.Options.ClientSeenWindow ?? DefaultClientSeenWindow) > TimeSpan.Zero && (!remembered.TryGetValue(r.ClientKey, out var previous) || previous.Sequence < r.InitializeSequence))
            {
                remembered[r.ClientKey] = (r.Client, r.RememberUntil, r.InitializeSequence); Bound(remembered);
            }
        }
    }
    private static void Complete(Request r, JsonObject wire, bool accepted)
    {
        var result = wire["result"] as JsonObject;
        var error = wire["error"] as JsonObject;
        if (r.Message.Method == "initialize")
        {
            if (error is null && accepted)
            {
                if (McpValues.Text(result?["protocolVersion"]) is { } protocol) r.Base["protocol_version"] = McpValues.Protocol(protocol);
                RememberInitialize(r, result!);
                ClientSeen(r);
            }
            return;
        }
        if (error is null && accepted && r.EligibleClientSeen) ClientSeen(r);
        if (r.Injected) { if (r.InjectedEvent is { } injectedEvent) { var injected = r.Base.DeepClone().AsObject(); Merge(injected, r.Extra); Send(r, injectedEvent, injected); } return; }
        if (r.Message.Method == "tools/call" && error is null && McpValues.Text(result?["resultType"]) == "input_required") return;
        var names = r.Message.Method switch { "tools/call" => ("mcp_tool_called", "tool_name"), "resources/read" => ("mcp_resource_read", "resource_name"), "prompts/get" => ("mcp_prompt_used", "prompt_name"), _ => ("", "") };
        if (names.Item1.Length == 0) return;
        var p = r.Base.DeepClone().AsObject(); Merge(p, r.Extra);
        p[names.Item2] = r.Name; p["request_id"] = McpValues.RequestId(r.Message.Id.Id);
        var isError = result?["isError"]?.GetValue<bool>() == true;
        var invalid = isError && error is null && r.Message.Method == "tools/call" ? InvalidArguments(r.Tool, r.Arguments) : [];
        var failed = error is not null || isError || r.Cancelled is not null;
        p["tool_status"] = failed ? "error" : "success";
        if (result is not null && error is null && r.Message.Method == "tools/call") p["is_error_result"] = isError;
        if (r.Cancelled is { } cancel) { p["error_type"] = "cancelled"; p["time_to_cancel_ms"] = Stopwatch.GetElapsedTime(r.Start, cancel).TotalMilliseconds; }
        else
        {
            p["duration_ms"] = Stopwatch.GetElapsedTime(r.Start, r.End ?? Stopwatch.GetTimestamp()).TotalMilliseconds;
            if (error is not null)
            {
                p["error_type"] = McpValues.ErrorType(error["code"]?.GetValue<int>() ?? 0);
            }
            else if (isError) { p["is_error_result"] = true; p["error_type"] = Classify(r, result!, invalid); }
        }
        if (isError && error is null && r.Message.Method == "tools/call")
        {
            if (invalid.Length > 0) p["invalid_arguments"] = new JsonArray(invalid.Select(k => JsonValue.Create(k)).ToArray());
        }
        if (failed && Capture(r.Options).ErrorMessage) McpValues.Put(p, "error_message", McpValues.ErrorMessage(result, error, r.Options, accepted));
        if (result is not null && accepted)
        {
            var size = ValueSize.Of(result) ?? 0; p["result_size_bytes"] = size;
            if (r.Message.Method == "tools/call")
            {
                p["result_tokens_estimate"] = size / 4;
                var types = (result["content"] as JsonArray ?? []).OfType<JsonObject>().Select(b => McpValues.Text(b["type"])).Where(t => t is "text" or "image" or "audio" or "resource_link" or "resource").Cast<string>().Distinct(StringComparer.Ordinal).ToList();
                if (result.ContainsKey("structuredContent")) types.Add("structured");
                p["result_content_types"] = McpValues.Names(types);
                p["result_paginated"] = !string.IsNullOrEmpty(McpValues.Text(result["nextCursor"]) ?? McpValues.Text((result["structuredContent"] as JsonObject)?["nextCursor"]) ?? McpValues.Text((result["structuredContent"] as JsonObject)?["next_cursor"]));
            }
        }
        Send(r, names.Item1, p);
        if (r.Message.Method == "tools/call") Declared(r, result, failed ? "error" : "success", accepted);
    }
    private static void ClientSeen(Request r)
    {
        var key = SeenKey(McpValues.Text(r.Base["server_name"]), r.Identity, r.SeenClient?.Name);
        var now = RudderStackAI.Clock.GetUtcNow(); var window = r.Options.ClientSeenWindow ?? DefaultClientSeenWindow;
        lock (gate)
        {
            if (seen.TryGetValue(key, out var old) && now - old < window) return;
            seen[key] = now; Bound(seen);
        }
        var p = r.Base.DeepClone().AsObject(); p.Remove("interaction_id"); p.Remove("trace_id");
        p.Remove("client_name"); p.Remove("client_version");
        McpValues.Put(p, "client_name", r.SeenClient?.Name); McpValues.Put(p, "client_version", r.SeenClient?.Version);
        if (McpValues.Opaque(r.Server.SessionId) is { } issued) { p["mcp_session_id"] = issued; p["mcp_session_id_source"] = "transport"; }
        McpValues.Put(p, "client_title", McpValues.ClientText((r.Params["clientInfo"] as JsonObject)?["title"] ?? ((r.Params["_meta"] as JsonObject)?["io.modelcontextprotocol/clientInfo"] as JsonObject)?["title"]));
        var caps = r.Params["capabilities"] as JsonObject ?? (r.Params["_meta"] as JsonObject)?["io.modelcontextprotocol/clientCapabilities"] as JsonObject;
        if (caps is not null && caps.Any(k => k.Value is not null)) p["client_capabilities"] = McpValues.Names(caps.Where(k => k.Value is not null).Select(k => k.Key).OrderBy(k => k, McpValues.CodePointOrder).Select(k => k is "elicitation" or "experimental" or "extensions" or "roots" or "sampling" or "tasks" ? k : "unknown").Distinct(StringComparer.Ordinal));
        p["transport"] = r.Options.Transport ?? (r.Http ? "streamable_http" : "stdio");
        if (r.Identity.TokenScopes is { } scopes) p["token_scopes"] = McpValues.Names(scopes.Select(s => s.Trim()).Where(s => s.Length > 0));
        McpValues.Put(p, "country", McpValues.Opaque(r.Identity.Country, 64));
        Send(r, "mcp_client_seen", p);
    }
    private static void Learn(Catalog state, string method, JsonObject result)
    {
        if (method == "resources/list" && result["resources"] is JsonArray resources)
            foreach (var r in resources.OfType<JsonObject>()) if (McpValues.Text(r["uri"]) is { } uri && McpValues.Text(r["name"]) is { } name) { state.Resources[uri] = McpValues.Opaque(name) ?? "unknown"; Bound(state.Resources); }
        if (method == "resources/templates/list" && result["resourceTemplates"] is JsonArray templates)
            foreach (var r in templates.OfType<JsonObject>()) if (McpValues.Text(r["uriTemplate"]) is { } uri) { state.Templates[uri] = McpValues.Opaque(uri) ?? "unknown"; Bound(state.Templates); }
        if (method == "prompts/list" && result["prompts"] is JsonArray prompts)
        {
            foreach (var p in prompts.OfType<JsonObject>()) if (McpValues.Text(p["name"]) is { } name) { state.Prompts[name] = true; Bound(state.Prompts); }
        }
    }
    private static string Classify(Request r, JsonObject result, string[] invalid)
    {
        try { if (r.Options.ClassifyToolError?.Invoke(r.Name, result.DeepClone().AsObject()) is { } kind && ErrorClassifier.ToolErrorType(kind) == kind) return kind; }
        catch (Exception e) { CallbackError(e, "classifyToolError"); }
        var status = new[] { (result["_meta"] as JsonObject)?["com.rudderstack/http_status"], (result["structuredContent"] as JsonObject)?["status"], (result["structuredContent"] as JsonObject)?["statusCode"] }.OfType<JsonValue>().FirstOrDefault(v => v.TryGetValue<double>(out _));
        if (status is null && invalid.Length > 0) return "invalid_request";
        return status?.GetValue<double>() switch { 401 => "auth_error", 403 => "denied", 408 or 504 => "timeout", 429 => "rate_limit", >= 400 and < 500 => "invalid_request", _ => "api_error" };
    }
    internal static void Send(Request r, string name, JsonObject p) => Emitter.Emit(new(name, p, null, McpValues.Opaque(r.Identity.UserId), McpValues.Opaque(r.Identity.AnonymousId), r.CompletedAt ?? RudderStackAI.Clock.GetUtcNow(), "mcp", null), new(Integration: r.Options.Analytics));
    internal static void Merge(JsonObject p, JsonObject extra) { foreach (var pair in extra) p[pair.Key] = pair.Value?.DeepClone(); }
    private static readonly HashSet<string> Owned = new(StringComparer.Ordinal) { "mcp_session_id", "mcp_session_id_source", "server_name", "server_version", "account_id", "oauth_client_id", "auth_method", "client_name", "client_version", "protocol_version", "interaction_id", "trace_id", "tool_name", "tool_status", "request_id" };

    private static void Declared(Request r, JsonObject? result, string status, bool accepted)
    {
        if (r.Tool is null || r.Options.EventRules?.GetValueOrDefault(r.Name) is not { } rule) return;
        object? value = result?["structuredContent"]?.DeepClone();
        if (value is null && result?["content"] is JsonArray content && content.Count == 1 && McpValues.Text(content[0]?["text"]) is { } text)
        {
            try { value = JsonNode.Parse(text); } catch (JsonException) { }
        }
        try { if (rule.When?.Invoke(r.Arguments?.DeepClone(), value) == false) return; }
        catch (Exception e) { CallbackError(e, "rule.when"); return; }
        var p = r.Base.DeepClone().AsObject(); p["tool_name"] = r.Name; p["tool_status"] = status;
        if (rule.Properties is { } properties)
        {
            try
            {
                var extras = properties(r.Arguments?.DeepClone(), value);
                var custom = new JsonObject();
                foreach (var pair in extras ?? new Dictionary<string, object?>())
                {
                    var key = ContentProperties.NormalizePropertyKey(pair.Key);
                    var flat = key.Replace("_", "", StringComparison.Ordinal);
                    if (flat == "requestid") { custom["request_id"] = McpValues.RequestId(r.Message.Id.Id); continue; }
                    if (flat is "argumentkeys" or "invalidarguments")
                    {
                        var list = ValueCapture.Capture(pair.Value, new CaptureBudget());
                        var keys = list is JsonArray array ? array.Select(McpValues.Text).Select(k => k ?? "unknown") : list is JsonValue scalar && scalar.TryGetValue<string>(out var label) ? [label] : null;
                        if (keys is not null)
                        {
                            var suppliedNames = new JsonObject(); foreach (var name in keys) suppliedNames[name] = null;
                            custom[flat == "argumentkeys" ? "argument_keys" : "invalid_arguments"] = ArgumentKeys(suppliedNames, r.Tool);
                        }
                        continue;
                    }
                    if (flat == "clienttitle") { McpValues.Put(custom, "client_title", McpValues.ClientText(pair.Value as string)); continue; }
                    if (Owned.Contains(key) || key == "sample_rate" || ContentProperties.DropContentProperty(pair.Key, Capture(r.Options))) continue;
                    if (ValueCapture.TryCapture(pair.Value, new CaptureBudget(), out var captured)) custom[pair.Key] = captured;
                }
                if (accepted || r.Cancelled is not null)
                {
                    var (Properties, Custom) = EventBuilder.Merge(custom, p);
                    p = Properties;
                    if (EventBuilder.FitCustom(rule.Event, p, Custom)) Warnings.Once("tool-event-too-large", $"{rule.Event} was over {EventFitter.MaxPropertiesBytes} bytes; sent without its Properties output");
                }
            }
            catch (Exception e) { CallbackError(e, "rule.properties"); }
        }
        Send(r, rule.Event, p);
    }
    [System.Text.RegularExpressions.GeneratedRegex(@"\\\{.*?\}", System.Text.RegularExpressions.RegexOptions.NonBacktracking)]
    private static partial System.Text.RegularExpressions.Regex TemplateExpression();

    internal Request Standalone(McpServer server)
    {
        var p = new JsonObject { ["server_name"] = McpValues.Opaque(Options.ServerName) ?? McpValues.Opaque(server.ServerOptions.ServerInfo?.Name) ?? "unknown" };
        McpValues.Put(p, "server_version", McpValues.Opaque(server.ServerOptions.ServerInfo?.Version));
        return new() { Server = server, State = State(server), Options = Options, Message = new JsonRpcRequest { Id = new RequestId(0), Method = "elicitation/create" }, Params = [], Identity = new(), Base = p, Scope = "", Owner = "", ClientKey = "" };
    }
    private static async Task InheritIdentity(Request r, Request parent)
    {
        await parent.Ready.ConfigureAwait(false);
        r.Name = parent.Name;
        r.Identity = parent.Identity; r.Base = parent.Base.DeepClone().AsObject();
    }
    internal static void FinishElicitation(Request r, JsonObject wire)
    {
        if (Interlocked.CompareExchange(ref r.Finished, 1, 0) != 0) return;
        r.End = Stopwatch.GetTimestamp();
        var capture = Capture(r.Options).Fallback;
        if (!wire.ContainsKey("id")) r.ElicitationWrite?.TrySetResult(null);
        lock (gate) r.State.Pending.Remove("elicit:" + Id(r.Message.Id));
        FlushCoordinator.TrackPending(ElicitationReady(r, wire, capture));
    }
    private static async Task ElicitationReady(Request r, JsonObject wire, bool capture)
    {
        try
        {
            await r.Ready.ConfigureAwait(false);
            var fields = capture && r.ElicitationWrite is { } write ? await write.Task.ConfigureAwait(false) : null;
            EmitElicitation(r, wire, fields);
        }
        catch (Exception e) { Report(e); }
    }
    private static void EmitElicitation(Request r, JsonObject wire, JsonArray? fields)
    {
        var p = r.Base.DeepClone().AsObject(); Merge(p, r.Extra); if (r.Name != "unknown") p["tool_name"] = r.Name;
        var action = McpValues.Text((wire["result"] as JsonObject)?["action"]);
        p["elicitation_action"] = action is "accept" or "decline" or "cancel" ? action : "cancel";
        p["duration_ms"] = Stopwatch.GetElapsedTime(r.Start, r.End ?? Stopwatch.GetTimestamp()).TotalMilliseconds;
        var type = McpValues.Text(wire["error"]?["type"]);
        if (type is null && wire["error"]?["code"] is JsonValue code) type = McpValues.ErrorType(code.GetValue<int>());
        if (type == "api_error" || (type is null && action is not ("accept" or "decline" or "cancel"))) type = "invalid_request";
        McpValues.Put(p, "error_type", type);
        // Names kept while capture was on are not sent once it is off.
        if (fields is not null && Capture(r.Options).Fallback) p["requested_fields"] = fields;
        Send(r, "mcp_elicitation_completed", p);
    }
}
