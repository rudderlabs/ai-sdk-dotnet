using System.Collections.Frozen;

namespace RudderStack.AI;

/// <summary>
/// Checks configured options and returns the copy the SDK keeps: <see langword="null"/>s restored to defaults,
/// dictionaries frozen so later changes to the app's instances have no effect. Messages name the option, never its value.
/// </summary>
internal static class OptionsValidator
{
    internal static AIOptions Validate(AIOptions candidate)
    {
        var options = candidate.Clone();
        // Typed as non-nullable, but null restores the default as in Node.
        options.CaptureContent = candidate.CaptureContent ?? CaptureContentPolicy.None;
        options.Limits = LimitsOf(candidate.Limits);
        options.SampleRates = SampleRatesOf(candidate.SampleRates);
        options.EventRules = EventRulesOf(candidate.EventRules);
        options.AzureDeploymentModels = AzureDeploymentModelsOf(candidate.AzureDeploymentModels);
        options.Prices = PricesOf(candidate.Prices);
        options.Classifier = ClassifierOf(candidate.Classifier);
        options.Evaluator = EvaluatorOf(candidate.Evaluator);
        return options;
    }

    private static Limits LimitsOf(Limits? limits)
    {
        if (limits is null) return new Limits();
        Positive(limits.MaxOpenInteractions, "Limits.MaxOpenInteractions");
        Positive(limits.MaxCallsPerInteraction, "Limits.MaxCallsPerInteraction");
        Positive(limits.MaxMapEntries, "Limits.MaxMapEntries");
        if (limits.InteractionTtl <= TimeSpan.Zero)
        {
            throw OutOfRange("Limits.InteractionTtl", "Limits.InteractionTtl must be a positive TimeSpan.");
        }
        return limits;
    }

    private static void Positive(int value, string name)
    {
        if (value < 1) throw OutOfRange(name, $"{name} must be a positive integer.");
    }

    private static FrozenDictionary<string, double>? SampleRatesOf(IReadOnlyDictionary<string, double>? rates)
    {
        if (rates is null) return null;
        foreach (var (eventName, rate) in rates)
        {
            if (string.IsNullOrEmpty(eventName))
            {
                throw Invalid(nameof(AIOptions.SampleRates), "SampleRates needs non-empty event names.");
            }
            if (!(rate >= 0 && rate <= 1))
            {
                throw OutOfRange(nameof(AIOptions.SampleRates), $"SampleRates[\"{eventName}\"] must be a number from 0 to 1.");
            }
        }
        return rates.ToFrozenDictionary(StringComparer.Ordinal);
    }

    private static FrozenDictionary<string, ToolEventRule>? EventRulesOf(IReadOnlyDictionary<string, ToolEventRule>? rules)
    {
        if (rules is null) return null;
        foreach (var (tool, rule) in rules)
        {
            if (string.IsNullOrEmpty(rule?.Event))
            {
                throw Invalid(nameof(AIOptions.EventRules), $"EventRules[\"{tool}\"]: Event must be a non-empty string.");
            }
            if (rule.Event.StartsWith("ai_", StringComparison.Ordinal) || rule.Event.StartsWith("mcp_", StringComparison.Ordinal))
            {
                throw Invalid(nameof(AIOptions.EventRules), $"EventRules[\"{tool}\"]: event names starting with ai_ or mcp_ are reserved.");
            }
        }
        return rules.ToFrozenDictionary(StringComparer.Ordinal);
    }

    private static FrozenDictionary<string, string>? AzureDeploymentModelsOf(IReadOnlyDictionary<string, string>? models)
    {
        if (models is null) return null;
        var lowered = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (deployment, model) in models)
        {
            if (string.IsNullOrEmpty(deployment) || string.IsNullOrEmpty(model))
            {
                throw Invalid(nameof(AIOptions.AzureDeploymentModels), "AzureDeploymentModels must map non-empty deployment names to models.");
            }
            lowered[deployment.ToLowerInvariant()] = model.ToLowerInvariant();
        }
        return lowered.ToFrozenDictionary(StringComparer.Ordinal);
    }

    private static FrozenDictionary<string, ModelPrice>? PricesOf(IReadOnlyDictionary<string, ModelPrice>? prices)
    {
        if (prices is null) return null;
        foreach (var (model, price) in prices)
        {
            if (string.IsNullOrEmpty(model) || price is null)
            {
                throw Invalid(nameof(AIOptions.Prices), "Prices must map non-empty model names to prices.");
            }
        }
        return prices.ToFrozenDictionary(StringComparer.Ordinal);
    }

    private static ClassifierOptions? ClassifierOf(ClassifierOptions? classifier)
    {
        if (classifier is null) return null;
        if (classifier.Classify is null) throw Invalid(nameof(AIOptions.Classifier), "Classifier.Classify must be set.");
        if (classifier.Timeout is { } timeout && timeout <= TimeSpan.Zero)
        {
            throw OutOfRange(nameof(AIOptions.Classifier), "Classifier.Timeout must be a positive TimeSpan.");
        }
        // Copies, so later changes to the app's lists have no effect.
        return classifier with { Intents = NamesOf(classifier.Intents, "Intents"), Outcomes = NamesOf(classifier.Outcomes, "Outcomes") };
    }

    private static string[]? NamesOf(IReadOnlyList<string>? names, string option)
    {
        if (names is null) return null;
        if (names.Count == 0 || names.Any(string.IsNullOrEmpty))
        {
            throw Invalid(nameof(AIOptions.Classifier), $"Classifier.{option} must be a non-empty list of non-empty strings.");
        }
        return [.. names];
    }

    private static EvaluatorOptions? EvaluatorOf(EvaluatorOptions? evaluator)
    {
        if (evaluator is not null && evaluator.Evaluate is null) throw Invalid(nameof(AIOptions.Evaluator), "Evaluator.Evaluate must be set.");
        return evaluator;
    }

    // ParamName is the option, not a method parameter. Never pass the value: ArgumentOutOfRangeException would echo it.
    private static ArgumentException Invalid(string option, string message) => new(message, option);

    private static ArgumentOutOfRangeException OutOfRange(string option, string message) => new(option, message);
}
