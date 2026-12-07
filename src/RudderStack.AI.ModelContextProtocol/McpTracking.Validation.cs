using System.Text.Json.Nodes;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace RudderStack.AI.ModelContextProtocol;

internal sealed partial class McpTracking
{
    private static Task LearnTools(McpServer server, JsonRpcRequest message, Catalog catalog, bool checkNativeNames)
    {
        if (server.ServerOptions.Handlers.ListToolsHandler is not { } handler) return Task.CompletedTask;
        lock (gate)
        {
            if (!catalog.ToolsLearning.IsCompleted) return catalog.ToolsLearning;
            var last = checkNativeNames ? catalog.NativeNamesCheckedAt : catalog.ToolsLearnedAt;
            if (last is { } learned && System.Diagnostics.Stopwatch.GetElapsedTime(learned) < TimeSpan.FromMinutes(1)) return Task.CompletedTask;
            var clientGeneration = catalog.ToolsClientGeneration;
            catalog.ToolsLearnedAt = System.Diagnostics.Stopwatch.GetTimestamp();
            if (checkNativeNames) catalog.NativeNamesCheckedAt = catalog.ToolsLearnedAt;
            return catalog.ToolsLearning = Task.Run(async () =>
            {
                var tools = new BoundedMap<Tool>();
                try
                {
                    await BackgroundRunner.WithTimeout(async token =>
                    {
                        string? cursor = null;
                        for (var page = 0; page < MaxListPages; page++)
                        {
                            var request = new RequestContext<ListToolsRequestParams>(server, new JsonRpcRequest { Id = message.Id, Method = "tools/list", Context = message.Context }, new() { Cursor = cursor });
                            var result = await handler(request, token).ConfigureAwait(false);
                            lock (gate)
                            {
                                foreach (var tool in result.Tools) tools[tool.Name] = tool;
                                Bound(tools);
                            }
                            cursor = result.NextCursor;
                            if (string.IsNullOrEmpty(cursor)) break;
                        }
                        return tools;
                    }, WriteBound).ConfigureAwait(false);
                    lock (gate)
                    {
                        // A complete client listing newer than this scan wins.
                        if (catalog.ToolsClientGeneration != clientGeneration) return;
                        catalog.Tools = tools;
                    }
                }
                catch (Exception e)
                {
                    lock (gate)
                    {
                        // Retain confirmed ownership without throttling retries of an incomplete scan; a newer complete client listing wins.
                        if (catalog.ToolsClientGeneration == clientGeneration)
                        {
                            foreach (var tool in tools) catalog.Tools[tool.Key] = tool.Value;
                            Bound(catalog.Tools);
                            catalog.NativeNamesCheckedAt = catalog.ToolsLearnedAt = null;
                        }
                    }
                    Report(e, "mcp.catalog");
                }
            }, CancellationToken.None);
        }
    }
    private static Task LearnPrompts(McpServer server, JsonRpcRequest message, Catalog catalog)
    {
        if (server.ServerOptions.Handlers.ListPromptsHandler is not { } handler) return Task.CompletedTask;
        lock (gate)
        {
            if (!catalog.PromptsLearning.IsCompleted) return catalog.PromptsLearning;
            if (catalog.PromptsLearnedAt is { } learned && System.Diagnostics.Stopwatch.GetElapsedTime(learned) < TimeSpan.FromMinutes(1)) return Task.CompletedTask;
            catalog.PromptsLearnedAt = System.Diagnostics.Stopwatch.GetTimestamp();
            return catalog.PromptsLearning = Task.Run(async () =>
            {
                try
                {
                    var prompts = await BackgroundRunner.WithTimeout(async token =>
                    {
                        var prompts = new BoundedMap<bool>();
                        string? cursor = null;
                        for (var page = 0; page < MaxListPages; page++)
                        {
                            var request = new RequestContext<ListPromptsRequestParams>(server, new JsonRpcRequest { Id = message.Id, Method = "prompts/list", Context = message.Context }, new() { Cursor = cursor });
                            var result = await handler(request, token).ConfigureAwait(false);
                            foreach (var prompt in result.Prompts) prompts[prompt.Name] = true;
                            Bound(prompts);
                            cursor = result.NextCursor;
                            if (string.IsNullOrEmpty(cursor)) break;
                        }
                        return prompts;
                    }, WriteBound).ConfigureAwait(false);
                    lock (gate) { foreach (var prompt in prompts) catalog.Prompts[prompt.Key] = true; Bound(catalog.Prompts); }
                }
                catch (Exception e) { Report(e, "mcp.catalog"); }
            }, CancellationToken.None);
        }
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
