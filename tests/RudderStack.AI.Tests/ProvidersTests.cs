using System.Text.Json;
using RudderStack.AI.TestKit;
using Xunit;

namespace RudderStack.AI.Tests;

public sealed class ProvidersTests
{
    private static readonly string[] Sections = ["cases", "router_cases", "requested_model_cases"];

    private static JsonElement Root => FixtureLoader.Load("providers-v0.1.json").Document.RootElement;

    public static TheoryData<string, int> FixtureRows =>
    [
        .. Sections.SelectMany(section => Enumerable.Range(0, Root.GetProperty(section).GetArrayLength()).Select(i => (section, i))),
    ];

    [Fact]
    public void Providers_FixtureTablesMatchEmbedded()
    {
        var aliases = Root.GetProperty("aliases").EnumerateObject().ToDictionary(p => p.Name, p => p.Value.GetString()!);
        var routers = Root.GetProperty("routers").EnumerateArray().Select(r => r.GetString()!).ToList();

        Assert.Equal(aliases.OrderBy(p => p.Key, StringComparer.Ordinal), ProviderNormalization.Aliases.OrderBy(p => p.Key, StringComparer.Ordinal));
        Assert.Equal(routers, ProviderNormalization.Routers);
    }

    [Theory]
    [MemberData(nameof(FixtureRows))]
    public void Providers_Fixture(string section, int index)
    {
        var row = Root.GetProperty(section)[index];
        var expected = row.GetProperty("expected").GetString();

        var actual = section switch
        {
            "cases" => ProviderNormalization.Normalize(row.GetProperty("input").GetString()),
            "router_cases" => ProviderNormalization.RoutedProvider(row.GetProperty("provider").GetString(), row.GetProperty("model").GetString()),
            _ => ProviderNormalization.RoutedModel(row.GetProperty("requested").GetString(), row.GetProperty("served").GetString()),
        };

        Assert.Equal(expected, actual);
    }

    [Fact]
    public void Normalize_EmptyIsAbsent()
    {
        Assert.Null(ProviderNormalization.Normalize(null));
        Assert.Null(ProviderNormalization.Normalize(""));
        Assert.Null(ProviderNormalization.RoutedProvider(null, "openai/gpt-4o"));
        Assert.Equal("openrouter", ProviderNormalization.RoutedProvider("openrouter", null));
        Assert.Equal("openrouter", ProviderNormalization.RoutedProvider("openrouter", "/gpt-4o"));
    }

    [Fact]
    public void CanonicalModel_AuditFixture()
    {
        var rows = FixtureLoader.Load("audit-normalisation-v0.1.json").Document.RootElement.GetProperty("canonical_models");

        Assert.NotEqual(0, rows.GetArrayLength());
        foreach (var row in rows.EnumerateArray())
        {
            var input = row.GetProperty("input").GetString()!;
            Assert.True(row.GetProperty("expected").GetString() == ProviderNormalization.CanonicalModel(input), input);
        }
    }

    [Theory]
    [InlineData("openai", "default", "standard")]
    [InlineData("openai", "auto", "standard")]
    [InlineData("openai", "standard_only", "standard")]
    [InlineData("openai", "flex", "flex")]
    [InlineData("openai", "priority", "fast")]
    [InlineData("openai", "scale", "other")]
    [InlineData("anthropic", "priority", "other")]
    [InlineData("firstParty", "priority", "other")]
    [InlineData("anthropic", "batch", "batch")]
    [InlineData("anthropic", " FAST ", "fast")]
    [InlineData(null, "priority", "fast")]
    [InlineData("openai", "", null)]
    [InlineData("openai", "  ", null)]
    [InlineData("openai", null, null)]
    public void NormalizeServiceTier_MatchesNode(string? provider, string? tier, string? expected) =>
        Assert.Equal(expected, ProviderNormalization.NormalizeServiceTier(tier, provider));

    [Theory]
    [InlineData("STOP", "stop")]
    [InlineData("MAX_TOKENS", "length")]
    [InlineData("SAFETY", "content_filter")]
    [InlineData("RECITATION", "content_filter")]
    [InlineData("BLOCKLIST", "content_filter")]
    [InlineData("PROHIBITED_CONTENT", "content_filter")]
    [InlineData("SPII", "content_filter")]
    [InlineData("IMAGE_SAFETY", "content_filter")]
    [InlineData("IMAGE_PROHIBITED_CONTENT", "content_filter")]
    [InlineData("IMAGE_RECITATION", "content_filter")]
    [InlineData("MALFORMED_FUNCTION_CALL", "MALFORMED_FUNCTION_CALL")]
    [InlineData(null, null)]
    public void GeminiFinishReason_MapsKnownValues(string? raw, string? expected) =>
        Assert.Equal(expected, ProviderNormalization.GeminiFinishReason(raw));

    [Theory]
    [InlineData("gpt-4o", "gpt-4o", true)]
    [InlineData("gpt-4o-2024-08-06", "gpt-4o", true)]
    [InlineData("claude-x-20250101", "claude-x", true)]
    [InlineData("claude-x-20250101-v1:0", "claude-x", true)]
    [InlineData("gpt-4o-latest", "gpt-4o", true)]
    [InlineData("qwen3:1.7b", "qwen3", true)]
    [InlineData("gpt-4o-mini", "gpt-4o", false)]
    [InlineData("gpt-4o-2024-08-06\n", "gpt-4o", false)]
    [InlineData("gpt-4", "gpt-4o", false)]
    public void IsVersionOf_MatchesVersionSuffixesOnly(string name, string @base, bool expected) =>
        Assert.Equal(expected, ProviderNormalization.IsVersionOf(name, @base));
}
