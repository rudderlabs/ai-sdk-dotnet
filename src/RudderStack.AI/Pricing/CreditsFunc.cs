namespace RudderStack.AI;

/// <summary>Prices one successful model call in your own credits; <see langword="null"/> when the call has no credit price.</summary>
/// <param name="input">The call to price.</param>
/// <returns>Credits, 0 or more, or <see langword="null"/>.</returns>
public delegate decimal? CreditsFunc(CreditsInput input);

/// <summary>The call <see cref="CreditsFunc"/> prices.</summary>
public sealed record CreditsInput;
