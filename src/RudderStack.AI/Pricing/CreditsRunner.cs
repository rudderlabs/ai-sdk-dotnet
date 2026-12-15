namespace RudderStack.AI;

/// <summary>Runs the configured <see cref="CreditsFunc"/> for one successful call (Node <c>interaction.ts</c> credits attempts).</summary>
internal static class CreditsRunner
{
    internal const int MaxAttempts = 3;

    /// <summary>
    /// The call's credits, or <see langword="null"/> when the hook declines, fails or keeps seeing a changing basis. Each
    /// attempt reads <paramref name="basis"/> (the input and its revision); the result counts only if
    /// <paramref name="revision"/> is unchanged after the hook returns, since a re-entrant or concurrent enrichment of the
    /// same call may have changed it. Call outside any SDK lock: the hook is user code.
    /// </summary>
    internal static decimal? Price(CreditsFunc hook, Func<(CreditsInput Input, long Revision)> basis, Func<long> revision) =>
        Price(hook, basis, (_, seen, _) => revision() == seen);

    internal static decimal? Price(CreditsFunc hook, Func<(CreditsInput Input, long Revision)> basis,
        Func<CreditsInput, long, decimal?, bool> accept, Func<int>? overlapAttempts = null)
    {
        for (var attempt = 0; attempt + (overlapAttempts?.Invoke() ?? 0) < MaxAttempts; attempt++)
        {
            var (input, seen) = basis();
            decimal? credits;
            try
            {
                credits = hook(input);
            }
            catch (Exception ex)
            {
                ErrorReporter.Report(ErrorKind.UserCallback, "credits", ex);
                return null;
            }
            if (credits < 0)
            {
                ErrorReporter.Report(ErrorKind.UserCallback, "credits",
                    new RudderStackAIException(ErrorKind.UserCallback, "credits must return a non-negative number or null"));
                return null;
            }
            if (accept(input, seen, credits)) return credits;
        }
        ErrorReporter.Report(ErrorKind.CreditsUnstable, "credits",
            new RudderStackAIException(ErrorKind.CreditsUnstable, "pricing basis changed during three credits attempts"));
        return null;
    }
}
