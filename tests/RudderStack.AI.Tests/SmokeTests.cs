using System.Reflection;
using RudderStack.AI.TestKit;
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
        // Survives release-please bumps; fails if Version.cs and the package <Version> drift apart.
        var informational = typeof(RudderStackAI).Assembly
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()!.InformationalVersion.Split('+')[0];
        Assert.Equal(RudderStackAI.Version, informational);

        var schema = Path.Combine(SpecPaths.Spec, "ai-events-v0.4.schema.json");
        Assert.True(File.Exists(schema), schema);
    }
}
