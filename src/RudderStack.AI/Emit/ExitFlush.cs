namespace RudderStack.AI;

/// <summary>
/// With <see cref="AIOptions.FlushOnExit"/>, flushes on <see cref="AppDomain.ProcessExit"/> what was sent since the
/// last flush, within 2 s. Best effort: the runtime bounds exit handlers and a client may already be disposed;
/// <c>ShutdownAsync</c> is the supported way to stop. Never throws and reports nothing.
/// </summary>
internal static class ExitFlush
{
    internal static readonly TimeSpan Timeout = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan Grace = TimeSpan.FromMilliseconds(500);
    private static int armed;
    private static int processExitHooked;

    /// <summary>Hooks the exit handler; tests replace it.</summary>
    internal static Action<EventHandler> Subscribe { get; set; } = HookProcessExit;

    /// <summary>Hooks the exit flush once, when the SDK first sends an event with <see cref="AIOptions.FlushOnExit"/> on.</summary>
    internal static void Arm()
    {
        if (!RudderStackAI.Options.FlushOnExit || Interlocked.Exchange(ref armed, 1) != 0) return;
        Subscribe(OnExit);
    }

    internal static void ResetForTests()
    {
        Volatile.Write(ref armed, 0);
        Subscribe = HookProcessExit;
    }

    private static void OnExit(object? sender, EventArgs e)
    {
        try
        {
            if (!RudderStackAI.Options.FlushOnExit || !FlushCoordinator.Unflushed) return;
            FlushCoordinator.FlushAsync(Timeout, CancellationToken.None, "flushOnExit", report: false).Wait(Timeout + Grace);
        }
        catch (Exception ex)
        {
            DebugLog.Write("exit flush failed (ignored)", ex);
        }
    }

    // At most one ProcessExit handler per process, whatever tests reset.
    private static void HookProcessExit(EventHandler handler)
    {
        if (Interlocked.Exchange(ref processExitHooked, 1) == 0) AppDomain.CurrentDomain.ProcessExit += handler;
    }
}
