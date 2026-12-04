using System.Text.Json;

namespace RudderStack.AI.TestKit;

/// <summary>Why a fixture case does not run on .NET.</summary>
public sealed record Skip(string Reason);

/// <summary>One entry of <c>tests/conformance-skips.json</c>.</summary>
/// <param name="Fixture">The fixture file name.</param>
/// <param name="Case">The case name, or <c>*</c> for every case of the fixture or <paramref name="Section"/>.</param>
/// <param name="Reason">Why it does not run on .NET.</param>
/// <param name="Section">
/// Dot path of the case array when the case is not in the <c>scenarios</c>/<c>cases</c> array (see <see cref="Fixture.Section"/>).
/// </param>
public sealed record SkipEntry(string Fixture, string Case, string Reason, string? Section = null)
{
    /// <summary>The <see cref="Case"/> that matches every case.</summary>
    public const string AnyCase = "*";
}

/// <summary>Decides whether a fixture case runs on .NET.</summary>
public static class Applicability
{
    private static readonly Lazy<IReadOnlyList<SkipEntry>> listed =
        new(() => ReadSkipList(Path.Combine(SpecPaths.Root, "tests", "conformance-skips.json")));

    /// <summary>The entries of <c>tests/conformance-skips.json</c>.</summary>
    public static IReadOnlyList<SkipEntry> Listed => listed.Value;

    /// <summary>
    /// The reason <paramref name="c"/> does not run, or null when it runs: the fixture's own
    /// <c>not_applicable.dotnet</c> or <c>sdks</c>, then the skip list (<see cref="Listed"/> unless
    /// <paramref name="skips"/> is given), then a step op or field no registered handler supports.
    /// <paramref name="section"/> is the case's array (<see cref="Fixture.Section"/>); null for <c>scenarios</c>/<c>cases</c>.
    /// </summary>
    public static Skip? Check(string fixture, FixtureCase c, OpRegistry ops, IReadOnlyList<SkipEntry>? skips = null, string? section = null)
    {
        ArgumentNullException.ThrowIfNull(c);
        ArgumentNullException.ThrowIfNull(ops);
        if (FixtureSkip(c) is { } own) return own;
        var entry = (skips ?? Listed).FirstOrDefault(e =>
            e.Fixture == fixture && e.Section == section && (e.Case == c.Name || e.Case == SkipEntry.AnyCase));
        if (entry is not null) return new Skip(entry.Reason);
        return c.Json.ValueKind == JsonValueKind.Object && c.Json.TryGetProperty("steps", out var steps)
            ? StepSkip(steps, ops)
            : null;
    }

    /// <summary>
    /// Skip-list entries that no longer apply, each described: the fixture or case is gone, or the
    /// fixture already skips the case itself. A non-empty result means the list needs updating.
    /// </summary>
    public static IReadOnlyList<string> StaleEntries(IReadOnlyList<SkipEntry>? skips = null)
    {
        var stale = new List<string>();
        foreach (var e in skips ?? Listed)
        {
            if (!File.Exists(Path.Combine(SpecPaths.Spec, "fixtures", e.Fixture)))
            {
                stale.Add($"{e.Fixture} / {e.Case}: no such fixture");
                continue;
            }
            var cases = e.Section is null ? FixtureLoader.Load(e.Fixture).Cases : FixtureLoader.Load(e.Fixture).Section(e.Section);
            if (e.Case == SkipEntry.AnyCase)
            {
                if (cases.Count == 0) stale.Add($"{e.Fixture} / {e.Section ?? "cases"}: no cases");
                continue;
            }
            var c = cases.FirstOrDefault(x => x.Name == e.Case);
            if (c is null) stale.Add($"{e.Fixture} / {e.Case}: no such case");
            else if (FixtureSkip(c) is { } own) stale.Add($"{e.Fixture} / {e.Case}: the fixture skips it already ({own.Reason})");
        }
        return stale;
    }

    private static Skip? FixtureSkip(FixtureCase c)
    {
        if (c.NotApplicableReason is { } reason)
        {
            return new Skip(string.IsNullOrWhiteSpace(reason)
                ? throw new InvalidOperationException($"case {c.Name}: not_applicable.dotnet needs a reason")
                : reason);
        }
        return c.Sdks is { } sdks && !sdks.Contains("dotnet")
            ? new Skip("case runs only on " + string.Join(", ", sdks))
            : null;
    }

    // Depth first in document order; nested `steps`, `during` and `children` lists are checked like the top level.
    private static Skip? StepSkip(JsonElement steps, OpRegistry ops)
    {
        if (steps.ValueKind != JsonValueKind.Array) return null;
        foreach (var step in steps.EnumerateArray())
        {
            if (step.ValueKind != JsonValueKind.Object || StepContext.StepName(step) is not { Length: > 0 } op) continue;
            if (!ops.Has(op)) return new Skip($"op {op} has no .NET handler");
            if (ops.Unsupported(op, step) is { } unsupported) return new Skip(unsupported);
            foreach (var field in step.EnumerateObject())
            {
                if (!ops.Supports(op, field.Name)) return new Skip($"op {op} field {field.Name} has no .NET support");
                if (field.Name is "steps" or "during" or "children" && StepSkip(field.Value, ops) is { } nested) return nested;
            }
        }
        return null;
    }

    private static List<SkipEntry> ReadSkipList(string path)
    {
        using var document = JsonDocument.Parse(File.ReadAllText(path));
        var entries = new List<SkipEntry>();
        foreach (var e in document.RootElement.EnumerateArray())
        {
            string Field(string key) =>
                e.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(v.GetString())
                    ? v.GetString()!
                    : throw new InvalidOperationException($"{path}: entry {e.GetRawText()} needs a non-empty \"{key}\"");
            string? section = null;
            if (e.TryGetProperty("section", out _)) section = Field("section");
            entries.Add(new SkipEntry(Field("fixture"), Field("case"), Field("reason"), section));
        }
        return entries;
    }
}
