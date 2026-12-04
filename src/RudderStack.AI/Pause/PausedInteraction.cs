using System.Text.Json;
using System.Text.Json.Nodes;

namespace RudderStack.AI;

/// <summary>Options of <see cref="Interaction.Pause"/>.</summary>
public sealed record PauseOptions
{
    /// <summary>What the run waits for: <c>approval</c>, <c>human_input</c>, <c>deferred_tool</c>, <c>auth_required</c> or <c>other</c>.</summary>
    public string? Reason { get; init; }

    /// <summary>The answer so far, sent as <c>response_text</c> only with content capture on.</summary>
    public string? ResponseText { get; init; }

    /// <summary>Custom properties of the paused <c>ai_response_received</c>; SDK-owned names are ignored.</summary>
    public IReadOnlyDictionary<string, object?>? ExtraProperties { get; init; }
}

/// <summary>
/// A paused run as JSON: store <see cref="ToJson"/> with the run's own state and pass the parsed snapshot as
/// <see cref="InteractionOptions.Resume"/> to continue the same interaction later, in any process. The keys match the
/// event properties and are the same in every RudderStack AI SDK. A snapshot holds no raw text; with model-call
/// capture on it can hold masked content of calls not sent yet, and the output of your tool event rules. Store it like
/// event payloads.
/// </summary>
public sealed class PausedInteraction
{
    internal PausedInteraction(JsonObject root) => Root = root;

    /// <summary>The interaction ID the snapshot continues.</summary>
    public string InteractionId => SnapshotText.Of(Root, "interaction_id") ?? "";

    internal JsonObject Root { get; }

    /// <summary>The snapshot as compact JSON.</summary>
    /// <returns>The JSON text.</returns>
    public string ToJson() => Root.ToJsonString(Json.Options);

    /// <summary>Reads a snapshot written by <see cref="ToJson"/> (or by another RudderStack AI SDK), validating it strictly.</summary>
    /// <param name="json">The JSON text.</param>
    /// <param name="snapshot">The snapshot; null when <paramref name="json"/> is not a valid one.</param>
    /// <param name="error">Why it is not valid; null on success.</param>
    /// <returns>True when <paramref name="json"/> is a valid snapshot.</returns>
    public static bool TryParse(string json, out PausedInteraction? snapshot, out string? error)
    {
        snapshot = null;
        try
        {
            if (string.IsNullOrWhiteSpace(json))
            {
                error = "empty";
                return false;
            }
            if (HasRepeatedKey(json))
            {
                error = "repeated key";
                return false;
            }
            var node = JsonNode.Parse(json, documentOptions: Json.Document);
            return TryOf(node, out snapshot, out error);
        }
        catch (Exception ex) when (ex is JsonException or ArgumentException or InvalidOperationException)
        {
            error = "not valid JSON";
            return false;
        }
    }

    // JsonNode keeps a repeated key until it is first read, then throws; one pass finds it at any depth.
    private static bool HasRepeatedKey(string json)
    {
        var reader = new Utf8JsonReader(System.Text.Encoding.UTF8.GetBytes(json), new JsonReaderOptions { MaxDepth = Json.Document.MaxDepth });
        var keys = new Stack<HashSet<string>?>();
        while (reader.Read())
        {
            switch (reader.TokenType)
            {
                case JsonTokenType.StartObject: keys.Push(new HashSet<string>(StringComparer.Ordinal)); break;
                case JsonTokenType.StartArray: keys.Push(null); break;
                case JsonTokenType.EndObject or JsonTokenType.EndArray: keys.Pop(); break;
                case JsonTokenType.PropertyName when !keys.Peek()!.Add(reader.GetString()!): return true;
            }
        }
        return false;
    }

    // A snapshot from an already parsed tree (a copy: the caller's tree is never kept or changed).
    internal static bool TryOf(JsonNode? node, out PausedInteraction? snapshot, out string? error)
    {
        snapshot = null;
        error = SnapshotValidator.Validate(node, out var canonical);
        if (error is not null) return false;
        snapshot = new PausedInteraction(canonical!);
        return true;
    }

    // The snapshot a fixture or app holds as JSON; a value that is not one warns once and yields null (a fresh run starts).
    internal static PausedInteraction? ParseOrWarn(string? json)
    {
        if (json is null) return null;
        if (TryParse(json, out var snapshot, out _)) return snapshot;
        Warnings.Once("invalid-resume", "resume: not a paused interaction snapshot; starting a new interaction");
        return null;
    }
}

/// <summary>JSON limits for snapshots: a context may sit at the capture depth, one level below the snapshot root.</summary>
internal static class Json
{
    internal static readonly JsonSerializerOptions Options = new() { MaxDepth = 256 };

    internal static readonly JsonDocumentOptions Document = new() { MaxDepth = 256 };

    internal static JsonNode? Copy(JsonNode node) => JsonNode.Parse(node.ToJsonString(Options), documentOptions: Document);
}
