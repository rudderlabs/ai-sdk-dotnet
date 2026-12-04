using System.Text.RegularExpressions;
using RudderStack.AI.TestKit;
using Xunit;

namespace RudderStack.AI.OpenAI.Tests;

public sealed partial class OpenAIConformanceTests : IDisposable
{
    private const string Conformance = "conformance-v0.4.json";

    public OpenAIConformanceTests() => RudderStackAI.ResetForTests();

    public void Dispose() => RudderStackAI.ResetForTests();

    // Every case that runs here and drives at least one `call` step: the OpenAI-route scenarios.
    public static TheoryData<string> Scenarios()
    {
        var ops = OpenAICallOps.Registry();
        var data = new TheoryData<string>();
        foreach (var c in FixtureLoader.Load(Conformance).Cases)
        {
            if (Applicability.Check(Conformance, c, ops) is null && CallStep().IsMatch(c.Json.GetRawText())) data.Add(c.Name);
        }
        return data;
    }

    [Theory]
    [MemberData(nameof(Scenarios))]
    public async Task Conformance_OpenAIScenarios(string name)
    {
        var ops = OpenAICallOps.Registry();
        var c = FixtureLoader.Load(Conformance).Cases.Single(x => x.Name == name);
        await new ScenarioRunner(ops).RunAsync(Conformance, c);
    }

    // A silent skip would pass an empty theory: the route's cases are counted.
    [Fact]
    public void Conformance_RunsCasesOnBothRoutes()
    {
        var ops = OpenAICallOps.Registry();
        var running = FixtureLoader.Load(Conformance).Cases.Where(c => Applicability.Check(Conformance, c, ops) is null).Select(c => c.Json.GetRawText()).ToList();
        Assert.True(running.Count(j => j.Contains("openai.chat", StringComparison.Ordinal)) >= 50);
        Assert.True(running.Count(j => j.Contains("openai.responses", StringComparison.Ordinal)) >= 10);
    }

    [GeneratedRegex("\"op\"\\s*:\\s*\"call\"", RegexOptions.CultureInvariant)]
    private static partial Regex CallStep();
}
