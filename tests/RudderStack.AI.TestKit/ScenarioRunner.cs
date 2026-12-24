using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace RudderStack.AI.TestKit;

/// <summary>Runs one scenario-shaped fixture case (FIXTURE-FORMAT.md, "Per scenario") through registered op handlers.</summary>
public sealed class ScenarioRunner(OpRegistry ops)
{
    private static readonly JsonElement EmptyConfig = JsonSerializer.Deserialize<JsonElement>("{}");
    private static readonly JsonSerializerOptions Indented = new() { WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    /// <summary>
    /// Resets the SDK, applies <c>config</c>, queues <c>replies</c> on a fresh <see cref="MockLlmHandler"/>, runs
    /// <c>steps</c>, then checks every event against the schema and the normalised events against <c>expected</c>.
    /// Throws <see cref="InvalidOperationException"/> listing every difference; an object <c>expected</c> goes to
    /// <see cref="OpRegistry.UseObjectExpectation"/>, and a case without <c>expected</c> is only schema-checked. It does
    /// not consult <see cref="Applicability"/>.
    /// </summary>
    /// <param name="fixture">The fixture file name.</param>
    /// <param name="c">The case.</param>
    /// <returns>The raw track calls the case produced, for fixtures whose expectations are not <c>expected</c>.</returns>
    public async Task<IReadOnlyList<RecordedTrack>> RunAsync(string fixture, FixtureCase c)
    {
        ArgumentNullException.ThrowIfNull(c);
        var json = c.Json;
        RudderStackAI.ResetForTests();
        if (json.TryGetProperty("default_prices", out var prices)) PriceRegistry.SetDefaultPrices(prices);
        using var llm = new MockLlmHandler();
        var context = new StepContext(fixture, c, llm, ops);

        var config = json.TryGetProperty("config", out var cfg) && cfg.ValueKind == JsonValueKind.Object ? cfg : EmptyConfig;
        if (ops.ConfigApplier is { } apply)
        {
            await apply(context, config).ConfigureAwait(false);
        }
        else if (config.EnumerateObject().Any())
        {
            throw new InvalidOperationException(
                $"{fixture} / {c.Name}: the case has a config but no config applier is registered (OpRegistry.UseConfigApplier)");
        }
        if (json.TryGetProperty("replies", out var replies))
        {
            foreach (var route in replies.EnumerateObject()) llm.Script(route.Name, [.. route.Value.EnumerateArray()]);
        }
        var hasExpected = json.TryGetProperty("expected", out var expected);
        if (hasExpected && expected.ValueKind is not (JsonValueKind.Array or JsonValueKind.Object))
        {
            throw new InvalidOperationException($"{fixture} / {c.Name}: expected must be an array of events or an object");
        }
        var byObject = hasExpected && expected.ValueKind == JsonValueKind.Object;
        if (byObject)
        {
            if (ops.ObjectExpectation is not { } handler)
            {
                throw new InvalidOperationException($"{fixture} / {c.Name}: expected is an object but no expectation checker is registered");
            }
            await handler.Begin(context, config).ConfigureAwait(false);
        }
        if (json.TryGetProperty("steps", out var steps)) await context.RunStepsAsync(steps).ConfigureAwait(false);

        var events = context.Events;
        var actual = new JsonArray([.. EventNormalizer.Normalize(events, Flag(json, "per_call_content"), Flag(json, "exact_call_timing"), Flag(json, "exact_tool_call_ids"))]);
        using var actualDocument = JsonDocument.Parse(actual.ToJsonString());

        var problems = new List<string>();
        for (var i = 0; i < events.Count; i++)
        {
            problems.AddRange(SchemaValidator.Errors(events[i].ToWire()).Select(error => $"[{i}] {events[i].Event} schema: {error}"));
        }
        problems.AddRange(byObject
            ? ops.ObjectExpectation!.Value.Check(context, expected)
            : hasExpected ? JsonDiff.Differences(expected, actualDocument.RootElement, Flag(json, "exact_numbers")) : []);
        // The app, not the SDK, supplies total_credits in v04_review_extra_fallback.
        if (fixture == "conformance-v0.4.json" && c.Name != "v04_review_extra_fallback")
        {
            foreach (var response in events.Where(e => e.Event == "ai_response_received" && (string?)e.Properties["response_status"] != "paused"))
            {
                if ((string?)response.Properties["interaction_id"] is { } id && context.Interactions.TryGetValue(id, out var interaction))
                    problems.AddRange(UsageParity.Differences(interaction.GetUsage(), response.Properties));
            }
        }
        if (problems.Count == 0) return events;

        var message = new StringBuilder($"{fixture} / {c.Name}");
        if (json.TryGetProperty("description", out var description)) message.Append(": ").Append(description.GetString());
        message.AppendLine();
        foreach (var problem in problems) message.AppendLine(problem);
        message.AppendLine("actual:").Append(actual.ToJsonString(Indented));
        throw new InvalidOperationException(message.ToString());
    }

    private static bool Flag(JsonElement c, string key) => c.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.True;
}
