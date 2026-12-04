using System.Text.Json;
using RudderStack.AI.TestKit;
using Xunit;

namespace RudderStack.AI.OpenAI.Tests;

public sealed class ImplicitSkipsTests
{
    // Fixtures whose cases have their own driver: the shared registry skips them, so listing them would turn that driver off.
    private static readonly string[] OwnDriver = ["explicit-context-v0.1.json"];

    // Every fixture case this project's registry cannot drive (an op or step field with no handler) must be named in
    // tests/conformance-skips.json with a reason: no case is skipped without anyone deciding so.
    [Fact]
    public void Conformance_NoUnlistedImplicitSkips()
    {
        var ops = OpenAICallOps.Registry();
        var unlisted = new List<string>();
        foreach (var file in Directory.GetFiles(Path.Combine(SpecPaths.Spec, "fixtures"), "*.json").Select(Path.GetFileName).Order(StringComparer.Ordinal))
        {
            if (OwnDriver.Contains(file)) continue; // JoinTests runs every case of explicit-context (its step field label is its own).
            var fixture = FixtureLoader.Load(file!);
            foreach (var (section, cases) in Sections(fixture))
            {
                foreach (var c in cases)
                {
                    var skip = Applicability.Check(file!, c, ops, [], section);
                    if (skip is null || !(skip.Reason.Contains("has no .NET handler", StringComparison.Ordinal) || skip.Reason.Contains("has no .NET support", StringComparison.Ordinal))) continue;
                    var listed = Applicability.Listed.Any(e => e.Fixture == file && e.Section == section && (e.Case == c.Name || e.Case == SkipEntry.AnyCase));
                    if (!listed) unlisted.Add($"{file} | {section ?? "-"} | {c.Name} | {skip.Reason}");
                }
            }
        }
        Assert.True(unlisted.Count == 0, $"{unlisted.Count} cases are skipped without a conformance-skips.json entry:\n" + string.Join('\n', unlisted));
    }

    [Fact]
    public void Conformance_SkipListHasNoStaleEntries() => Assert.Empty(Applicability.StaleEntries());

    // The default case array, and every array of objects under the root that holds cases with steps.
    private static IEnumerable<(string? Section, IReadOnlyList<FixtureCase> Cases)> Sections(Fixture fixture)
    {
        yield return (null, fixture.Cases);
        var paths = new List<string>();
        Walk(fixture.Document.RootElement, "", paths);
        foreach (var path in paths)
        {
            if (path is "scenarios" or "cases") continue;
            yield return (path, fixture.Section(path));
        }
    }

    private static void Walk(JsonElement node, string path, List<string> found)
    {
        if (node.ValueKind == JsonValueKind.Array)
        {
            if (node.EnumerateArray().Any(e => e.ValueKind == JsonValueKind.Object && e.TryGetProperty("steps", out var steps) && steps.ValueKind == JsonValueKind.Array)) found.Add(path);
            return;
        }
        if (node.ValueKind != JsonValueKind.Object) return;
        foreach (var p in node.EnumerateObject()) Walk(p.Value, path.Length == 0 ? p.Name : path + "." + p.Name, found);
    }
}
