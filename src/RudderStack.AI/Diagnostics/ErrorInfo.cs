namespace RudderStack.AI;

/// <summary>The second argument of <see cref="AIOptions.OnError"/>: what failed and where.</summary>
/// <param name="Kind">The failure kind.</param>
/// <param name="Where">The SDK step or the callback that failed, for example <c>track</c> or <c>flush</c>.</param>
/// <param name="Reason">Why pause was refused (<c>in_callback</c> or <c>pricing_in_flight</c>); otherwise <see langword="null"/>.</param>
public sealed record ErrorInfo(ErrorKind Kind, string Where, string? Reason);
