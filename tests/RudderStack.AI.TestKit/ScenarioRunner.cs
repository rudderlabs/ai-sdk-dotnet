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
    /// Throws <see cref="InvalidOperationException"/> listing every difference; a case without <c>expected</c> is only
    /// schema-checked. It does not consult <see cref="Applicability"/>.
    /// </summary>
    /// <param name="fixture">The fixture file name.</param>
    /// <param name="c">The case.</param>
    /// <returns>The raw track calls the case produced, for fixtures whose expectations are not <c>expected</c>.</returns>
    public async Task<IReadOnlyList<RecordedTrack>> RunAsync(string fixture, FixtureCase c)
    {
        ArgumentNullException.ThrowIfNull(c);
        var json = c.Json;
        RudderStackAI.ResetForTests();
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
        if (json.TryGetProperty("steps", out var steps)) await context.RunStepsAsync(steps).ConfigureAwait(false);

        var events = context.Events;
        var actual = new JsonArray([.. EventNormalizer.Normalize(events, Flag(json, "per_call_content"), Flag(json, "exact_call_timing"))]);
        var hasExpected = json.TryGetProperty("expected", out var expected);
        if (hasExpected && expected.ValueKind != JsonValueKind.Array)
        {
            throw new InvalidOperationException($"{fixture} / {c.Name}: expected must be an array of events");
        }
        using var actualDocument = JsonDocument.Parse(actual.ToJsonString());

        var problems = new List<string>();
        for (var i = 0; i < events.Count; i++)
        {
            problems.AddRange(SchemaValidator.Errors(events[i].ToWire()).Select(error => $"[{i}] {events[i].Event} schema: {error}"));
        }
        if (hasExpected) problems.AddRange(JsonDiff.Differences(expected, actualDocument.RootElement, Flag(json, "exact_numbers")));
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
