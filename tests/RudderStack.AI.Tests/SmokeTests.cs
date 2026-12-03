using RudderStack.AI;
using Xunit;

namespace RudderStack.AI.Tests;

public class SmokeTests
{
    [Fact]
    public void Constants_MatchSpec()
    {
        Assert.Equal("ai-sdk-dotnet", RudderStackAI.LibraryName);
        Assert.Equal("0.4.0", RudderStackAI.SpecVersion);
        Assert.Equal("ai_system", RudderStackAI.SystemAnonymousId);
        Assert.Equal("0.0.0", RudderStackAI.Version);

        var schema = Path.Combine(FindSpecDir(), "ai-events-v0.4.schema.json");
        Assert.True(File.Exists(schema), schema);
    }

    // Walks up from the test binary to the first directory containing spec/.
    private static string FindSpecDir()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            var spec = Path.Combine(dir.FullName, "spec");
            if (Directory.Exists(spec)) return spec;
        }
        throw new DirectoryNotFoundException("spec/ not found above " + AppContext.BaseDirectory);
    }
}
