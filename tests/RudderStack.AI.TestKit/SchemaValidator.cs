using System.Text.Json;
using System.Text.Json.Nodes;
using Json.Schema;

namespace RudderStack.AI.TestKit;

/// <summary>Checks emitted track calls against <c>spec/ai-events-v0.4.schema.json</c> and the SDK's <c>wrapperLibrary</c>.</summary>
public static class SchemaValidator
{
    private const string SchemaId = "https://rudderstack.com/schemas/ai-events/0.4.0";
    private static readonly HashSet<string> Integrations = new(StringComparer.Ordinal) { "manual", "openai", "microsoft-extensions-ai", "tracing" };
    private static readonly HashSet<string> Events = new(StringComparer.Ordinal)
    {
        "ai_user_prompt_created", "ai_response_received", "ai_llm_response_received", "ai_interaction_classified",
        "ai_interaction_scored", "ai_user_action", "ai_limit_reached", "ai_task_started",
        "mcp_client_seen", "mcp_tool_called", "mcp_elicitation_completed", "mcp_capability_requested",
        "mcp_feedback_submitted", "mcp_resource_read", "mcp_prompt_used", "mcp_event_subscription_changed", "mcp_event_delivered",
    };
    private static readonly Lazy<Dictionary<string, JsonSchema>> definitions = new(Load);

    /// <summary>
    /// Problems in one message (<see cref="RecordedTrack.ToWire"/>), empty when it conforms: <c>properties</c>
    /// against <c>$defs/&lt;event&gt;</c> (a customer-named event carrying <c>tool_status</c> against
    /// <c>$defs/declared_tool_event</c>), an identity, and <c>context.wrapperLibrary</c> name, version, spec version
    /// and integration.
    /// </summary>
    public static IReadOnlyList<string> Errors(JsonObject wireEvent)
    {
        ArgumentNullException.ThrowIfNull(wireEvent);
        var name = TextOf(wireEvent["event"]) ?? "";
        var properties = wireEvent["properties"] as JsonObject ?? [];
        var declared = name.Length > 0 && !name.StartsWith("ai_", StringComparison.Ordinal)
            && !name.StartsWith("mcp_", StringComparison.Ordinal) && properties["tool_status"] is not null;
        if (!declared && !Events.Contains(name)) return [$"unknown event {name}"];
        var schema = definitions.Value[declared ? "declared_tool_event" : name];

        var errors = new List<string>();
        if (string.IsNullOrEmpty(TextOf(wireEvent["userId"])) && string.IsNullOrEmpty(TextOf(wireEvent["anonymousId"])))
        {
            errors.Add("missing userId/anonymousId");
        }
        if (properties.ContainsKey("spec_version")) errors.Add("spec_version must not be a property");
        var wrapper = wireEvent["context"]?["wrapperLibrary"] as JsonObject;
        if (TextOf(wrapper?["name"]) != RudderStackAI.LibraryName) errors.Add("wrapperLibrary.name is " + Show(wrapper?["name"]));
        if (TextOf(wrapper?["version"]) != RudderStackAI.Version) errors.Add("wrapperLibrary.version is " + Show(wrapper?["version"]));
        if (TextOf(wrapper?["specVersion"]) != RudderStackAI.SpecVersion) errors.Add("wrapperLibrary.specVersion is " + Show(wrapper?["specVersion"]));
        if (!Integrations.Contains(TextOf(wrapper?["integration"]) ?? "")) errors.Add("wrapperLibrary.integration is " + Show(wrapper?["integration"]));

        using var instance = JsonDocument.Parse(properties.ToJsonString());
        var results = schema.Evaluate(instance.RootElement, new EvaluationOptions { OutputFormat = OutputFormat.List });
        if (!results.IsValid)
        {
            var before = errors.Count;
            foreach (var node in (results.Details ?? []).Prepend(results).Where(n => n.Errors is not null))
            {
                foreach (var (keyword, message) in node.Errors!)
                {
                    errors.Add($"properties{node.InstanceLocation} {keyword}: {message}");
                }
            }
            if (errors.Count == before) errors.Add("properties do not match $defs/" + (declared ? "declared_tool_event" : name));
        }
        return errors;
    }

    // Event schemas and the customer-named tool template, each a $ref into the spec schema, built once.
    private static Dictionary<string, JsonSchema> Load()
    {
        var text = File.ReadAllText(Path.Combine(SpecPaths.Spec, "ai-events-v0.4.schema.json"));
        var options = new BuildOptions { SchemaRegistry = new SchemaRegistry() };
        JsonSchema.FromText(text, options);
        return Events.Append("declared_tool_event").ToDictionary(
            name => name,
            name => JsonSchema.FromText(
                $$"""{ "$schema": "https://json-schema.org/draft/2020-12/schema", "$ref": "{{SchemaId}}#/$defs/{{name}}" }""", options),
            StringComparer.Ordinal);
    }

    private static string? TextOf(JsonNode? node) =>
        node is JsonValue value && value.GetValueKind() == JsonValueKind.String ? value.GetValue<string>() : null;

    private static string Show(JsonNode? node) => TextOf(node) ?? node?.ToJsonString() ?? "(absent)";
}
