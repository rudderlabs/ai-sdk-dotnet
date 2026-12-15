namespace RudderStack.AI;

internal enum CostSource
{
    Default,
    Registered,
    Reported,
}

internal static class CostSources
{
    internal static string Wire(this CostSource source) => source switch
    {
        CostSource.Default => "default",
        CostSource.Registered => "registered",
        CostSource.Reported => "reported",
        _ => throw new ArgumentOutOfRangeException(nameof(source)),
    };

    internal static CostSource? Parse(string? source) => source switch
    {
        "default" => CostSource.Default,
        "registered" => CostSource.Registered,
        "reported" => CostSource.Reported,
        _ => null,
    };

    internal static CostSource? LeastCertain(CostSource? first, CostSource? second) =>
        first is null || second < first ? second : first;
}
