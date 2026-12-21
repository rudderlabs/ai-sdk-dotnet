using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace RudderStack.AI.ModelContextProtocol;

internal static partial class McpValues
{
    internal static string? Text(JsonNode? n) => n is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;
    internal static string Cap(string s, int max) => string.Concat(s.EnumerateRunes().Take(max).Select(r => r.ToString()));
    internal static string? Opaque(string? s, int max = 256) => s is null || s.Trim().Length == 0 ? null : Cap(s.Trim(), max);
    internal static bool Sensitive(string s) => RudderStackAI.MaskText(s) != s;
    internal static string? SafeCut(string? s, int max) => string.IsNullOrEmpty(s) || Sensitive(s) ? null : Sensitive(Cap(s, max)) ? null : Cap(s, max);
    private static string? Clean(string? s) => s is null ? null : Whitespace().Replace(string.Concat(s.Where(c => char.GetUnicodeCategory(c) != UnicodeCategory.Control)), " ").Trim(' ');
    [GeneratedRegex(@"\s+")]
    private static partial Regex Whitespace();
    internal static string? ClientText(JsonNode? n) => ClientText(Text(n));
    internal static string? ClientText(string? s) => Clean(s) is { Length: > 0 } c ? SafeCut(RudderStackAI.MaskText(c), 64) : null;
    internal static string? ClientVersion(string? s) => Clean(s) is { } c && Match(c, @"\A[0-9][0-9A-Za-z.+-]{0,31}\z") && !Sensitive(c) ? c : null;
    internal static string? ResolvedToolName(string? s) => string.IsNullOrEmpty(s) ? null : Match(s, @"\A[A-Za-z0-9_./-]{1,128}\z") && !Sensitive(s) ? s : "unknown";
    internal static string? AgentText(string? s, int max, RudderStackMcpOptions? options = null)
    {
        // JavaScript trim excludes NEL and includes BOM; identifier trim uses Unicode White_Space.
        s = s?.Trim("\u0009\u000a\u000b\u000c\u000d\u0020\u00a0\u1680\u2000\u2001\u2002\u2003\u2004\u2005\u2006\u2007\u2008\u2009\u200a\u2028\u2029\u202f\u205f\u3000\ufeff".ToCharArray());
        if (string.IsNullOrEmpty(s) || Redactor.TooLong(s)) return null;
        var global = RudderStackAI.Options.Clone();
        if (options?.Redact is { } redact) global.Redact = redact;
        if (options?.RedactHook is { } hook) global.RedactHook = hook;
        return SafeCut(Redactor.Apply(s, global).Text, max);
    }
    internal static string? ClientId(string? s) => s is not null && Match(s.Trim(), @"\A(?:[0-9a-fA-F]{32}|[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12})\z") && s.Any(c => c is (>= '1' and <= '9') or (>= 'a' and <= 'f') or (>= 'A' and <= 'F')) ? s.Trim() : null;
    internal static string? SessionId(JsonNode? issued, JsonNode? header) => SessionId(Text(issued), Text(header));
    internal static string? SessionId(string? issued, string? header) => Opaque(issued) ?? ClientId(header);
    internal static string? SessionSource(string? issued, string? header) => Opaque(issued) is not null ? "transport" : ClientId(header) is not null ? "client_header" : null;
    internal static bool NoSession(string? issued, string? header) => Opaque(issued) is null && Opaque(header) is null;
    private static readonly Dictionary<string, string> ConversationKeys = new(StringComparer.Ordinal)
    {
        ["openai-mcp"] = "openai/session",
        ["codex-mcp-client"] = "sessionId",
        ["visual studio code"] = "vscode.conversationId",
        ["visual studio code - insiders"] = "vscode.conversationId",
        ["claude-code"] = "com.anthropic/session",
        ["anthropic/claudeai"] = "com.anthropic/session",
        ["cursor"] = "gen_ai.conversation.id",
        ["cursor-vscode"] = "gen_ai.conversation.id",
    };
    /// <summary>The client's own conversation ID for its <c>client_name</c>, hashed; the raw value is never kept (spec/fixtures/mcp-derived-session-v0.1.json).</summary>
    internal static string? Conversation(string? clientName, JsonObject? meta)
    {
        if (clientName is null || meta is null || !ConversationKeys.TryGetValue(string.Concat(clientName.Select(c => c is >= 'A' and <= 'Z' ? (char)(c + 32) : c)), out var key)) return null;
        var value = Opaque(Text(meta[key]), int.MaxValue);
        if (value is null || value.Length > 128 || value.Any(c => c is < ' ' or > '~')) return null;
        if (key is "sessionId" or "vscode.conversationId")
        {
            value = value.ToLowerInvariant();
            if (!Match(value, @"\A[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}\z") || !value.Any(c => c is (>= '1' and <= '9') or (>= 'a' and <= 'f'))) return null;
        }
        return "sha256:" + Hash(key + ":" + value)[..16];
    }
    internal static JsonObject Joins(JsonNode? meta)
    {
        var p = new JsonObject();
        if (meta is not JsonObject) return p;
        Put(p, "interaction_id", ClientId(Text(meta?["com.rudderstack/interaction_id"])));
        var trace = Text(meta?["traceparent"])?.Trim();
        var m = Regex.Match(trace ?? "", @"\A([0-9a-f]{2})-([0-9a-f]{32})-([0-9a-f]{16})-[0-9a-f]{2}(-.*)?\z", RegexOptions.Singleline, TimeSpan.FromSeconds(1));
        var id = m.Success && m.Groups[1].Value != "ff" && !(m.Groups[1].Value == "00" && m.Groups[4].Success) && m.Groups[2].Value.Any(c => c != '0') && m.Groups[3].Value.Any(c => c != '0') ? m.Groups[2].Value : null;
        Put(p, "trace_id", id ?? ClientId(Text(meta?["com.rudderstack/trace_id"])));
        return p;
    }
    internal static JsonObject CallerModel(JsonNode? meta)
    {
        if (meta is not JsonObject) return [];
        foreach (var key in new[] { "io.modelcontextprotocol/aiInvocation", "x-codex-turn-metadata" })
        {
            var s = meta[key] is JsonObject o ? Text(o["model"])?.Trim() : null;
            if (string.IsNullOrEmpty(s)) continue;
            var excluded = new[] { ".gguf", ".ggml", ".bin", ".safetensors", ".onnx", ".pt", ".pth", ".ckpt", ".tflite", ".mlmodel", ".mlpackage" };
            var valid = s.Length <= 64 && Match(s, @"\A([A-Za-z0-9][A-Za-z0-9_-]*/)?[A-Za-z0-9][A-Za-z0-9._:+-]*(@[0-9]+)?\z") && !s.StartsWith("arn:", StringComparison.OrdinalIgnoreCase) && !excluded.Any(e => s.EndsWith(e, StringComparison.OrdinalIgnoreCase)) && !Sensitive(s);
            return new() { ["caller_model"] = valid ? s : "unknown", ["caller_model_source"] = "client_metadata" };
        }
        return [];
    }
    internal static McpClientInfo? Client(JsonNode? n) => n is JsonObject o ? Client(new McpClientInfo { Name = Text(o["name"]), Version = Text(o["version"]) }) : null;
    internal static McpClientInfo? Client(McpClientInfo? c)
    {
        var name = ClientText(c?.Name); var version = ClientVersion(c?.Version);
        return name is null && version is null ? null : new() { Name = name, Version = version };
    }
    internal static McpClientInfo? UserAgent(string? s)
    {
        var product = s?.Trim(' ', '\t').Split([' ', '\t'])[0];
        if (string.IsNullOrEmpty(product)) return null;
        var parts = product.Split('/', 2); var key = parts[0].ToLowerInvariant();
        var name = key switch { "claude-code" => "claude-code", "claude" or "claude-user" => "Anthropic/ClaudeAI", "cursor" => "Cursor", "openai-mcp" => "openai-mcp", "codex_cli_rs" or "codex-mcp-client" => "codex-mcp-client", "opencode" => "opencode", "copilot-cli" => "copilot-cli", "devin-mcp-client" => "rmcp", _ => "other" };
        return new() { Name = name, Version = name == "other" || key == "devin-mcp-client" || parts.Length < 2 ? null : Match(parts[1], @"\A[0-9][0-9A-Za-z.+-]{0,31}\z") ? parts[1] : null };
    }
    internal static string? ErrorMessage(JsonNode? result, JsonNode? error, RudderStackMcpOptions? o = null, bool accepted = true) => !accepted ? null : AgentText(error is JsonObject e ? Text(e["message"]) : result?["content"] is JsonArray a ? string.Join('\n', a.OfType<JsonObject>().Where(c => Text(c["type"]) == "text" && Text(c["text"]) is not null).Select(c => Text(c["text"]))) : null, 200, o);
    internal static string RequestId(object? id) => id switch { string { Length: > 0 } s => "sha256:" + Hash(s)[..16], long n when n is >= -9007199254740991 and <= 9007199254740991 => n.ToString(CultureInfo.InvariantCulture), _ => "unknown" };
    internal static string Hash(string s) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(s))).ToLowerInvariant();
    internal static string Protocol(string? s) => s is not null && Match(s, @"\A[0-9]{4}-[0-9]{2}-[0-9]{2}\z") ? s : "unknown";
    internal static bool Match(string s, string pattern) => Regex.IsMatch(s, pattern, RegexOptions.CultureInvariant | RegexOptions.NonBacktracking, TimeSpan.FromSeconds(1));
    internal static void Put(JsonObject p, string key, string? s) { if (!string.IsNullOrEmpty(s)) p[key] = s; }
    internal static string[] Closed(IReadOnlyList<string>? values) => [.. (values ?? []).Select(s => s.Trim()).Where(s => s.Length > 0).Append("other").Distinct(StringComparer.Ordinal)];
    internal static readonly IComparer<string> CodePointOrder = Comparer<string>.Create((a, b) =>
    {
        var x = a.EnumerateRunes().Select(r => r.Value).ToArray(); var y = b.EnumerateRunes().Select(r => r.Value).ToArray();
        for (var i = 0; i < Math.Min(x.Length, y.Length); i++) if (x[i] != y[i]) return x[i].CompareTo(y[i]);
        return x.Length.CompareTo(y.Length);
    });
    internal static JsonArray Names(IEnumerable<string> keys) => new(keys.Take(100).Select(k => JsonValue.Create(Cap(k, 64))).ToArray());
    internal const int MaxLabelLength = 64;
    internal const int MaxListItems = 100;
    /// <summary>
    /// <c>requested_fields</c> of a form elicitation (spec/fixtures/mcp-requested-fields-v0.1.json): the top-level property
    /// names of its <c>requestedSchema</c> in code point order, each cut, deduplicated, capped. The server builds this schema
    /// at call time, so a name the built-in rules would mask, whole or cut, is left out.
    /// </summary>
    internal static JsonArray? RequestedFields(JsonNode? pars)
    {
        try
        {
            if (pars is not JsonObject o || Text(o["mode"]) == "url" || (o["requestedSchema"] as JsonObject)?["properties"] is not JsonObject props) return null;
            string[] names;
            try { names = [.. props.Select(p => p.Key)]; }
            catch (ArgumentException)
            {
                // A case-insensitive object with names that differ only by case, or a repeated name, throws; its JSON keeps them.
                using var json = JsonDocument.Parse(props.ToJsonString());
                names = [.. json.RootElement.EnumerateObject().Select(p => p.Name)];
            }
            return RequestedFields(names);
        }
        catch (Exception) { return null; } // a schema that fails to read costs the names, not the event
    }
    /// <summary><c>requested_fields</c> from a form elicitation's property names.</summary>
    internal static JsonArray? RequestedFields(IEnumerable<string> names)
    {
        var kept = new List<string>();
        // A name over the masking cap is dropped unscanned, before sorting compares it.
        foreach (var name in names.Where(k => !Redactor.TooLong(k)).OrderBy(k => k, CodePointOrder))
        {
            if (kept.Count == MaxListItems) break;
            var cut = Cap(name, MaxLabelLength);
            if (Sensitive(name) || Sensitive(cut) || (kept.Count > 0 && kept[^1] == cut)) continue;
            kept.Add(cut);
        }
        return kept.Count == 0 ? null : Names(kept);
    }
    internal static JsonNode? Canonical(JsonNode? n) => n switch { JsonObject o => new JsonObject(o.OrderBy(p => p.Key, CodePointOrder).Select(p => KeyValuePair.Create(p.Key, Canonical(p.Value)))), JsonArray a => new JsonArray([.. a.Select(Canonical)]), _ => n?.DeepClone() };
    internal static string ErrorType(int code) => code switch { -32700 or -32600 or -32601 or -32602 or -32020 or -32021 or -32022 => "invalid_request", -32001 => "timeout", -32000 => "connection_error", -32042 => "auth_error", _ => "api_error" };
}
