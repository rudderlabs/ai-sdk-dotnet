namespace RudderStack.AI;

/// <summary>A model's price in USD per one million tokens.</summary>
/// <param name="InputPerMillion">USD per million input tokens.</param>
/// <param name="OutputPerMillion">USD per million output tokens.</param>
public sealed record ModelPrice(decimal InputPerMillion, decimal OutputPerMillion);
