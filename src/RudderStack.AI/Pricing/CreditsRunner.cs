namespace RudderStack.AI;

/// <summary>Runs the configured <see cref="CreditsFunc"/> for one successful call (Node <c>interaction.ts</c> credits attempts).</summary>
internal static class CreditsRunner
{
    internal const int MaxAttempts = 3;

    internal static (decimal? Credits, bool Failed) Invoke(CreditsFunc hook, CreditsInput input)
    {
        decimal? credits;
        try
        {
            credits = hook(input);
        }
        catch (Exception ex)
        {
            ErrorReporter.Report(ErrorKind.UserCallback, "credits", ex);
            return (null, true);
        }
        if (credits >= 0 || credits is null) return (credits, false);
        ErrorReporter.Report(ErrorKind.UserCallback, "credits",
            new RudderStackAIException(ErrorKind.UserCallback, "credits must return a non-negative number or null"));
        return (null, true);
    }

    internal static void ReportUnstable() =>
        ErrorReporter.Report(ErrorKind.CreditsUnstable, "credits",
            new RudderStackAIException(ErrorKind.CreditsUnstable, "pricing basis changed during three credits attempts"));
}
