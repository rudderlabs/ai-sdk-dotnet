namespace RudderStack.AI.TestKit;

/// <summary>Locates the repository's shared spec from a test binary.</summary>
public static class SpecPaths
{
    private static readonly Lazy<string> root = new(FindRoot);

    /// <summary>The repository root: the nearest directory above the test binary that holds the spec.</summary>
    public static string Root => root.Value;

    /// <summary>The shared spec directory (<c>spec/</c>).</summary>
    public static string Spec => Path.Combine(Root, "spec");

    private static string FindRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            if (File.Exists(Path.Combine(dir.FullName, "spec", "ai-events-v0.4.schema.json"))) return dir.FullName;
        }
        throw new DirectoryNotFoundException("spec/ai-events-v0.4.schema.json not found above " + AppContext.BaseDirectory);
    }
}
