using System.Text.Json;
using RudderStack.AI.TestKit;
using Xunit;

namespace RudderStack.AI.Extensions.AI.Tests;

public sealed class ChatClientConformanceTests : IDisposable
{
    public ChatClientConformanceTests() => RudderStackAI.ResetForTests();

    public void Dispose() => RudderStackAI.ResetForTests();

    private static readonly Lazy<List<(string Fixture, string Case, string Field, string Reason)>> Limits = new(() =>
    {
        using var document = JsonDocument.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "meai-limits.json")));
        return [.. document.RootElement.EnumerateArray().Select(e => (
            e.GetProperty("fixture").GetString()!, e.GetProperty("case").GetString()!, e.GetProperty("field").GetString()!, e.GetProperty("reason").GetString()!))];
    });

    public static TheoryData<string, string> Cases() => [.. ChatClientConformance.InScope().Select(x => (x.Fixture, x.Case.Name))];

    [Fact]
    public void ChatClientConformance_RunsTheOpenAiChatCases() => Assert.True(ChatClientConformance.InScope().Count() >= 80);

    [Theory]
    [MemberData(nameof(Cases))]
    public async Task ChatClientConformance_Case(string fixture, string name)
    {
        var c = ChatClientConformance.InScope().Single(x => x.Fixture == fixture && x.Case.Name == name).Case;
        var limit = Limits.Value.FirstOrDefault(l => l.Fixture == fixture && l.Case == name);
        var run = new ScenarioRunner(ChatClientConformance.Registry()).RunAsync(fixture, ChatClientConformance.Rewritten(c));
        if (limit.Case is null)
        {
            await run;
            return;
        }
        // A listed limit must still be real: a case that passes now leaves the list.
        await Assert.ThrowsAnyAsync<Exception>(() => run);
    }

    [Fact]
    public void ChatClientConformance_LimitsListOnlyRealCases()
    {
        var inScope = ChatClientConformance.InScope().Select(x => (x.Fixture, x.Case.Name)).ToHashSet();
        Assert.All(Limits.Value, l => Assert.Contains((l.Fixture, l.Case), inScope));
        Assert.All(Limits.Value, l => Assert.False(string.IsNullOrWhiteSpace(l.Reason)));
    }
}
