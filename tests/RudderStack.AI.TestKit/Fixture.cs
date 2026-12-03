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
}

/// <summary>One fixture case.</summary>
/// <param name="Name">The case's <c>name</c>, else its <c>id</c>, else <c>#index</c>.</param>
/// <param name="Json">The case object.</param>
/// <param name="NotApplicableReason">The case's <c>not_applicable.dotnet</c> reason.</param>
/// <param name="Sdks">The case's <c>sdks</c>: the only drivers that run it; null when absent (all run it).</param>
public sealed record FixtureCase(string Name, JsonElement Json, string? NotApplicableReason, IReadOnlyList<string>? Sdks);
