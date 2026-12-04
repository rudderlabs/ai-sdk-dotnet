using System.Text.Json.Nodes;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace RudderStack.AI.ModelContextProtocol;

internal sealed partial class McpTracking
{
    private static async ValueTask LearnTools(McpServer server, JsonRpcRequest message, Catalog catalog, bool checkNativeNames, CancellationToken ct)
    {
        if (server.ServerOptions.Handlers.ListToolsHandler is not { } handler) return;
        lock (gate)
        {
            var last = checkNativeNames ? catalog.NativeNamesCheckedAt : catalog.ToolsLearnedAt;
            if (last is { } learned && System.Diagnostics.Stopwatch.GetElapsedTime(learned) < TimeSpan.FromMinutes(1)) return;
            catalog.ToolsLearnedAt = System.Diagnostics.Stopwatch.GetTimestamp();
            if (checkNativeNames) catalog.NativeNamesCheckedAt = catalog.ToolsLearnedAt;
        }
        try
        {
            string? cursor = null;
            for (var page = 0; page < 100; page++)
            {
                var request = new RequestContext<ListToolsRequestParams>(server, new JsonRpcRequest { Id = message.Id, Method = "tools/list", Context = message.Context }, new() { Cursor = cursor });
                var result = await handler(request, ct).ConfigureAwait(false);
                lock (gate) { foreach (var tool in result.Tools) catalog.Tools[tool.Name] = tool; Bound(catalog.Tools); }
                cursor = result.NextCursor;
                if (string.IsNullOrEmpty(cursor)) break;
            }
        }
        catch (Exception e) { Report(e, "mcp.catalog"); }
    }
    private static string[] InvalidArguments(Tool? tool, JsonObject? args)
    {
        if (tool is null || JsonNode.Parse(tool.InputSchema.GetRawText()) is not JsonObject schema) return [];
        var supplied = args ?? []; var props = schema["properties"] as JsonObject ?? [];
        var bad = new HashSet<string>(StringComparer.Ordinal);
        foreach (var required in (schema["required"] as JsonArray ?? []).Select(McpValues.Text).OfType<string>()) if (!supplied.ContainsKey(required)) bad.Add(required);
        foreach (var pair in supplied)
        {
            if (props[pair.Key] is not JsonObject property)
            {
                if (schema["additionalProperties"]?.GetValueKind() == System.Text.Json.JsonValueKind.False) bad.Add(pair.Key);
                continue;
            }
            if ((property.ContainsKey("type") && !MatchesType(property["type"], pair.Value)) || (property["enum"] is JsonArray values && !values.Any(v => JsonNode.DeepEquals(v, pair.Value))) || (property.ContainsKey("const") && !JsonNode.DeepEquals(property["const"], pair.Value))) bad.Add(pair.Key);
        }
        return [.. bad.OrderBy(k => k, McpValues.CodePointOrder).Select(k => props.ContainsKey(k) ? k : "unknown").Distinct(StringComparer.Ordinal).Take(100)];
    }
    private static bool MatchesType(JsonNode? type, JsonNode? value)
    {
        if (type is JsonArray types) return types.Any(t => MatchesType(t, value));
        var kind = value?.GetValueKind() ?? System.Text.Json.JsonValueKind.Null;
        return McpValues.Text(type) switch
        {
            "string" => kind == System.Text.Json.JsonValueKind.String,
            "boolean" => kind is System.Text.Json.JsonValueKind.True or System.Text.Json.JsonValueKind.False,
            "number" => kind == System.Text.Json.JsonValueKind.Number,
            "integer" => value is JsonValue n && n.TryGetValue<double>(out var d) && d == Math.Truncate(d),
            "object" => value is JsonObject,
            "array" => value is JsonArray,
            "null" => value is null,
            _ => true,
        };
    }
}
