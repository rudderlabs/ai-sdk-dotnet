using System.Text.Json;

namespace RudderStack.AI.TestKit;

/// <summary>A parsed shared fixture file and its cases.</summary>
public sealed class Fixture(string fileName, JsonDocument document, IReadOnlyList<FixtureCase> cases)
{
    /// <summary>The file name under <c>spec/fixtures/</c>.</summary>
    public string FileName { get; } = fileName;

    /// <summary>The whole file. Shared and never disposed: fixtures live for the test run.</summary>
    public JsonDocument Document { get; } = document;

    /// <summary>The entries of the file's <c>scenarios</c> array, else its <c>cases</c> array.</summary>
    public IReadOnlyList<FixtureCase> Cases { get; } = cases;

    /// <summary>
    /// The entries of another case array, by dot path from the root (<c>resolution</c>, <c>spans.cases</c>); empty when
    /// the path does not lead to an array.
    /// </summary>
    public IReadOnlyList<FixtureCase> Section(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        var node = Document.RootElement;
        foreach (var key in path.Split('.'))
        {
            if (node.ValueKind != JsonValueKind.Object || !node.TryGetProperty(key, out node)) return [];
        }
        if (node.ValueKind != JsonValueKind.Array) return [];
        var index = 0;
        return [.. node.EnumerateArray().Select(c => FixtureLoader.ToCase(c, index++))];
    }
}

/// <summary>One fixture case.</summary>
/// <param name="Name">The case's <c>name</c>, else its <c>id</c>, else <c>#index</c>.</param>
/// <param name="Json">The case object.</param>
/// <param name="NotApplicableReason">The case's <c>not_applicable.dotnet</c> reason.</param>
/// <param name="Sdks">The case's <c>sdks</c>: the only drivers that run it; null when absent (all run it).</param>
public sealed record FixtureCase(string Name, JsonElement Json, string? NotApplicableReason, IReadOnlyList<string>? Sdks);
