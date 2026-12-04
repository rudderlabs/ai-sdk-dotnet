using System.Collections.Frozen;
using System.Text.RegularExpressions;

namespace RudderStack.AI;

/// <summary>Provider labels, router vendors, model identity and finish reasons (Node <c>provider-normalization.ts</c>).</summary>
internal static partial class ProviderNormalization
{
    /// <summary>Framework and router labels and their canonical names; equal to <c>spec/fixtures/providers-v0.1.json</c>.</summary>
    internal static readonly FrozenDictionary<string, string> Aliases = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["amazon_bedrock"] = "aws.bedrock",
        ["amazon-bedrock"] = "aws.bedrock",
        ["bedrock"] = "aws.bedrock",
        ["anthropicaws"] = "aws.bedrock",
        ["google_vertexai"] = "gcp.vertex_ai",
        ["google.vertex"] = "gcp.vertex_ai",
        ["vertex"] = "gcp.vertex_ai",
        ["vertex_ai"] = "gcp.vertex_ai",
        ["anthropicgooglecloud"] = "gcp.vertex_ai",
        ["google_genai"] = "gcp.gemini",
        ["google.generative-ai"] = "gcp.gemini",
        ["gemini"] = "gcp.gemini",
        ["azure"] = "azure.ai.openai",
        ["azure_openai"] = "azure.ai.openai",
        ["foundry"] = "azure.ai.inference",
        ["firstparty"] = "anthropic",
        ["mistralai"] = "mistral",
        ["litellm_proxy"] = "litellm",
    }.ToFrozenDictionary(StringComparer.Ordinal);

    /// <summary>Gateways and routers: a call's real vendor is the served model's prefix (<c>openai/gpt-4o</c>).</summary>
    internal static readonly IReadOnlyList<string> Routers = ["openrouter", "litellm", "gateway"];

    private static readonly FrozenDictionary<string, string> GeminiFinishReasons = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["STOP"] = "stop",
        ["MAX_TOKENS"] = "length",
        ["SAFETY"] = "content_filter",
        ["RECITATION"] = "content_filter",
        ["BLOCKLIST"] = "content_filter",
        ["PROHIBITED_CONTENT"] = "content_filter",
        ["SPII"] = "content_filter",
        ["IMAGE_SAFETY"] = "content_filter",
        ["IMAGE_PROHIBITED_CONTENT"] = "content_filter",
        ["IMAGE_RECITATION"] = "content_filter",
    }.ToFrozenDictionary(StringComparer.Ordinal);

    /// <summary>A provider label's canonical name, looked up trimmed and lower-cased; an unknown label is returned unchanged.</summary>
    internal static string? Normalize(string? provider)
    {
        if (string.IsNullOrEmpty(provider)) return null;
        return Aliases.GetValueOrDefault(provider.Trim().ToLowerInvariant(), provider);
    }

    /// <summary>The vendor of a router's vendor-prefixed model (<c>openrouter</c> + <c>openai/gpt-4o</c> is <c>openai</c>); otherwise <paramref name="provider"/>.</summary>
    internal static string? RoutedProvider(string? provider, string? model)
    {
        var slash = model?.IndexOf('/', StringComparison.Ordinal) ?? -1;
        if (string.IsNullOrEmpty(provider) || slash <= 0) return provider;
        if (!Routers.Contains(Normalize(provider)!.Trim().ToLowerInvariant())) return provider;
        return Normalize(model![..slash]);
    }

    /// <summary>
    /// The requested model when a router or fallback served another one; <see langword="null"/> when the served model is
    /// the requested one, with or without a vendor prefix or version suffix.
    /// </summary>
    internal static string? RoutedModel(string? requested, string? served)
    {
        if (string.IsNullOrEmpty(requested) || string.IsNullOrEmpty(served)) return null;
        var a = Bare(requested);
        var b = Bare(served);
        return IsVersionOf(a, b) || IsVersionOf(b, a) ? null : requested;
    }

    /// <summary>Whether <paramref name="name"/> is <paramref name="base"/>, or it followed by a version suffix (date, snapshot, version, tag).</summary>
    internal static bool IsVersionOf(string name, string @base) =>
        name.StartsWith(@base, StringComparison.Ordinal) &&
        (name.Length == @base.Length || VersionSuffix().IsMatch(name.AsSpan(@base.Length)));

    /// <summary>A Gemini <c>finishReason</c> as a spec <c>finish_reason</c>; unknown values pass through.</summary>
    internal static string? GeminiFinishReason(string? raw) => raw is null ? null : GeminiFinishReasons.GetValueOrDefault(raw, raw);

    /// <summary>
    /// A provider-reported service tier as a spec <c>service_tier</c>: <c>default</c>/<c>auto</c> are <c>standard</c>,
    /// <c>priority</c> is <c>fast</c> except at Anthropic, where Priority Tier is committed capacity (<c>other</c>);
    /// <c>scale</c> and anything unknown are <c>other</c>; blank is <see langword="null"/>.
    /// </summary>
    internal static string? NormalizeServiceTier(string? tier, string? provider = null)
    {
        if (string.IsNullOrWhiteSpace(tier)) return null;
        var t = tier.Trim().ToLowerInvariant();
        return t switch
        {
            "batch" or "flex" or "standard" or "fast" or "other" => t,
            "default" or "auto" or "standard_only" => "standard",
            "priority" => string.Equals(Normalize(provider), "anthropic", StringComparison.OrdinalIgnoreCase) ? "other" : "fast",
            _ => "other",
        };
    }

    private const int MaxModelLength = 256;

    /// <summary>Claude family name shared by direct, Bedrock, Vertex and Agent SDK calls (lower-cased); other IDs stay intact.</summary>
    internal static string CanonicalModel(string model)
    {
        // Real model IDs are short; the strip loop is quadratic, and this runs under the interaction lock.
        if (model.Length > MaxModelLength) return model;
        var value = model[(model.LastIndexOf('/') + 1)..];
        for (; ; )
        {
            var stripped = DatedSuffix().Replace(TagSuffix().Replace(BedrockVersionSuffix().Replace(
                AnthropicPrefix().Replace(ProfilePrefix().Replace(value, "", 1), "", 1), "", 1), "", 1), "", 1);
            if (stripped == value) break;
            value = stripped;
        }
        return value.Contains("claude", StringComparison.OrdinalIgnoreCase) ? value.ToLowerInvariant() : model;
    }

    // Bedrock's `[region.]anthropic.` prefix and `-v1:0` suffix, and Vertex's `@<date>`, name the model Anthropic serves as `claude-…-<date>`.
    private static string Bare(string model)
    {
        if (model.Length > MaxModelLength) return model;
        var value = model[(model.LastIndexOf('/') + 1)..].ToLowerInvariant();
        value = BedrockClaude().Replace(value, "$1", 1);
        return VertexDate().Replace(value, "$1-$2", 1);
    }

    // `\z`, not `$`: .NET's `$` also matches before a final newline, JavaScript's does not.
    [GeneratedRegex(@"^(?:-[0-9]{4}-[0-9]{2}-[0-9]{2}|-[0-9]{8}|-[0-9]{3,4}|-v[0-9]+(?:\.[0-9]+)*|-latest)*(?:[:@][0-9a-z._-]+)?\z", RegexOptions.CultureInvariant)]
    private static partial Regex VersionSuffix();

    [GeneratedRegex(@"^(?:[a-z-]+\.)?anthropic\.(claude-.*?)(?:-v[0-9]+:[0-9]+)?\z", RegexOptions.CultureInvariant)]
    private static partial Regex BedrockClaude();

    [GeneratedRegex(@"^(claude-.*)@([0-9]{8})\z", RegexOptions.CultureInvariant)]
    private static partial Regex VertexDate();

    [GeneratedRegex(@"^(?:us|us-gov|eu|apac|jp|au|in|global)\.", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ProfilePrefix();

    [GeneratedRegex(@"^anthropic\.", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex AnthropicPrefix();

    [GeneratedRegex(@"(?:-v[0-9]+:[0-9]+|:[0-9]+)\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex BedrockVersionSuffix();

    [GeneratedRegex(@"@[0-9a-z._-]+\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex TagSuffix();

    [GeneratedRegex(@"-[0-9]{8}\z", RegexOptions.CultureInvariant)]
    private static partial Regex DatedSuffix();
}
