using System.Diagnostics;
using System.IO.Compression;
using System.Xml.Linq;
using RudderStack.AI.TestKit;
using Xunit;

namespace RudderStack.AI.Extensions.AI.Tests;

public sealed class PackTests
{
    [Fact]
    public void Pack_ProviderDependsOnCoreExactVersion()
    {
        var output = Path.Combine(Path.GetTempPath(), "rudderstack-ai-pack-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(output);
        try
        {
            var dotnet = Environment.GetEnvironmentVariable("DOTNET_ROOT") is { Length: > 0 } root ? Path.Combine(root, "dotnet") : "dotnet";
            var pack = new ProcessStartInfo(dotnet, ["pack", Path.Combine(SpecPaths.Root, "src", "RudderStack.AI.Extensions.AI", "RudderStack.AI.Extensions.AI.csproj"), "-c", "Release", "-o", output, "-p:Version=1.2.3", "--nologo"])
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            using (var process = Process.Start(pack)!)
            {
                var log = process.StandardOutput.ReadToEnd() + process.StandardError.ReadToEnd();
                process.WaitForExit();
                Assert.True(process.ExitCode == 0, log);
            }

            using var package = ZipFile.OpenRead(Path.Combine(output, "RudderStack.AI.Extensions.AI.1.2.3.nupkg"));
            using var nuspec = package.Entries.Single(e => e.Name == "RudderStack.AI.Extensions.AI.nuspec").Open();
            var spec = XDocument.Load(nuspec);
            var dependencies = spec.Descendants().Where(e => e.Name.LocalName == "dependency").ToDictionary(e => (string)e.Attribute("id")!, e => (string)e.Attribute("version")!);
            Assert.Equal("[1.2.3]", dependencies["RudderStack.AI"]);
            // Microsoft.Extensions.AI stays a range: apps choose their version (CI's deps job pins it with ProviderVersions).
            if (Environment.GetEnvironmentVariable("ProviderVersions") is null) Assert.Contains(",", dependencies["Microsoft.Extensions.AI"], StringComparison.Ordinal);
            Assert.Contains(package.Entries, e => e.FullName == "packageIcon.png");
            Assert.Contains(package.Entries, e => e.FullName == "README.md");
        }
        finally
        {
            Directory.Delete(output, true);
        }
    }
}
