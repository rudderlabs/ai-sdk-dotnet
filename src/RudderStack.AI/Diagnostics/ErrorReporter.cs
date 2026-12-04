namespace RudderStack.AI;

/// <summary>
/// Hands contained failures to <see cref="AIOptions.OnError"/> (at most once per kind per 60 s) or, without a hook,
/// writes one warning per kind per process naming the exception's type only. Never throws.
/// </summary>
internal static class ErrorReporter
{
    private static readonly TimeSpan Every = TimeSpan.FromSeconds(60);
    private static readonly object Gate = new();
    private static readonly Dictionary<ErrorKind, long> LastCall = [];

    /// <param name="kind">What failed.</param>
    /// <param name="where">The SDK step or callback that failed; SDK-chosen, never user data.</param>
    /// <param name="ex">The contained exception; <see langword="null"/> passes a <see cref="RudderStackAIException"/>.</param>
    /// <param name="reason">Why pause was refused, for <see cref="ErrorKind.PauseRefused"/>.</param>
    internal static void Report(ErrorKind kind, string where, Exception? ex, string? reason = null)
    {
        try
        {
            var error = ex ?? new RudderStackAIException(kind, $"{kind.ToWire()} in {where}");
            DebugLog.Write($"{kind.ToWire()} in {where}", error);
            var hook = RudderStackAI.Options.OnError;
            if (hook is null)
            {
                var detail = reason is null
                    ? $"{where} failed ({DebugLog.TypeName(error)})"
                    : $"{where} refused ({reason})";
                Warnings.Once(WarningKey(kind), $"{detail} [{kind.ToWire()}]; your code is unaffected");
                return;
            }

            var clock = RudderStackAI.Clock;
            var now = clock.GetTimestamp();
            lock (Gate)
            {
                if (LastCall.TryGetValue(kind, out var last) && clock.GetElapsedTime(last, now) < Every) return;
                LastCall[kind] = now;
            }
            try
            {
                using (CallbackGuard.EnterErrorHandler()) hook(error, new ErrorInfo(kind, where, reason));
            }
            catch (Exception hookError)
            {
                DebugLog.Write("OnError threw (ignored)", hookError);
            }
        }
        catch (Exception)
        {
            // Reporting must never be the failure.
        }
    }

    /// <summary>Lets the hook and the warning of every kind fire again (a new <see cref="AIOptions.OnError"/>).</summary>
    internal static void Rearm()
    {
        foreach (var kind in Enum.GetValues<ErrorKind>()) Rearm(kind);
    }

    /// <summary>Lets the hook and the warning of <paramref name="kind"/> fire again.</summary>
    internal static void Rearm(ErrorKind kind)
    {
        lock (Gate) LastCall.Remove(kind);
        Warnings.Rearm(WarningKey(kind));
    }

    internal static void ResetForTests()
    {
        lock (Gate) LastCall.Clear();
    }

    private static string WarningKey(ErrorKind kind) => "error:" + kind.ToWire();
}
