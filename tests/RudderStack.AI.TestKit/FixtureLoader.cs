using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;

namespace RudderStack.AI.TestKit;

/// <summary>Reads shared fixtures from <c>spec/fixtures/</c>.</summary>
public static class FixtureLoader
{
    // conformance-v0.4.json is over 2 MB and every theory row reads it, so each file is parsed once.
    private static readonly ConcurrentDictionary<string, Lazy<Fixture>> cache = new(StringComparer.Ordinal);

    /// <summary>Loads <c>spec/fixtures/<paramref name="fileName"/></c>, parsed once per test run.</summary>
    public static Fixture Load(string fileName) =>
        cache.GetOrAdd(fileName, name => new Lazy<Fixture>(
            () => Parse(name, File.ReadAllText(Path.Combine(SpecPaths.Spec, "fixtures", name))))).Value;

    /// <summary>Parses fixture-shaped JSON (a top-level <c>scenarios</c> or <c>cases</c> array).</summary>
    public static Fixture Parse(string fileName, string json)
    {
        var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        var cases = new List<FixtureCase>();
        if (root.TryGetProperty("scenarios", out var list) || root.TryGetProperty("cases", out list))
        {
            var index = 0;
            foreach (var c in list.EnumerateArray()) cases.Add(ToCase(c, index++));
        }
        return new Fixture(fileName, document, cases);
    }

    internal static FixtureCase ToCase(JsonElement c, int index)
    {
        var name = StringOf(c, "name") ?? StringOf(c, "id") ?? ("#" + index.ToString(CultureInfo.InvariantCulture));
        string? notApplicable = null;
        if (c.TryGetProperty("not_applicable", out var na) && na.ValueKind == JsonValueKind.Object)
        {
            notApplicable = StringOf(na, "dotnet");
        }
        List<string>? sdks = null;
        if (c.TryGetProperty("sdks", out var s) && s.ValueKind == JsonValueKind.Array)
        {
            sdks = [.. s.EnumerateArray().Select(e => e.GetString()!)];
        }
        return new FixtureCase(name, c, notApplicable, sdks);
    }

    private static string? StringOf(JsonElement e, string key) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String
            ? v.GetString()
            : null;
}
