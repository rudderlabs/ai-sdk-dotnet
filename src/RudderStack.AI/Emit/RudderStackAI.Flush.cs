namespace RudderStack.AI;

public static partial class RudderStackAI
{
    /// <summary>
    /// Waits for the SDK's pending work (classifications, evaluations), then sends everything queued in every RudderStack
    /// client the SDK has used (the configured one, and those given to interactions, contexts and integrations) until
    /// their queues are empty, all within one <paramref name="timeout"/>. Call it before a script, worker or serverless
    /// handler exits. Does not end open interactions (<c>ShutdownAsync</c> does, and is the supported way to stop).
    /// Never throws.
    /// </summary>
    /// <example>
    /// <code>
    /// await RudderStackAI.FlushAsync(TimeSpan.FromSeconds(5));
    /// </code>
    /// </example>
    /// <param name="timeout">Longest wait for the pending work and every client together; 10 s when null or negative.</param>
    /// <param name="ct">Stops waiting early; the result is then <see langword="false"/>.</param>
    /// <returns>
    /// <see langword="true"/> when everything finished in time and no client's <c>Flush</c> threw. Otherwise
    /// <see langword="false"/>: a timeout is reported as <see cref="ErrorKind.FlushTimeout"/>, and a client's exception
    /// is passed, unchanged, to <see cref="AIOptions.OnError"/> as <see cref="ErrorKind.FlushFailed"/> (your own later
    /// <c>Flush</c> finds an empty queue and could not report it). A client still flushing past the deadline keeps
    /// going, and its failure is reported when it comes.
    /// </returns>
    public static Task<bool> FlushAsync(TimeSpan? timeout = null, CancellationToken ct = default) =>
        FlushCoordinator.FlushAsync(timeout, ct);

    /// <summary>Blocking <see cref="FlushAsync"/>, for code that cannot await. Never throws.</summary>
    /// <param name="timeout">Longest wait for the pending work and every client together; 10 s when null or negative.</param>
    /// <returns><see langword="true"/> when everything finished in time and no client's <c>Flush</c> threw.</returns>
    public static bool Flush(TimeSpan? timeout = null) =>
        FlushCoordinator.FlushAsync(timeout, CancellationToken.None).GetAwaiter().GetResult();
}
