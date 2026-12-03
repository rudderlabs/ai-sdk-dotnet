namespace RudderStack.AI;

/// <summary>Entry point of the RudderStack AI SDK.</summary>
public static partial class RudderStackAI
{
    /// <summary>Value written to <c>context.wrapperLibrary.name</c>.</summary>
    public const string LibraryName = "ai-sdk-dotnet";

    /// <summary>AI events spec version the SDK emits.</summary>
    public const string SpecVersion = "0.4.0";

    /// <summary>Anonymous ID used for events with no user or anonymous identity.</summary>
    public const string SystemAnonymousId = "ai_system";

    private static readonly object ConfigureGate = new();
    private static AIOptions options = new();

    /// <summary>The validated options in force; replaced whole by <see cref="Configure"/>, never changed in place.</summary>
    internal static AIOptions Options => Volatile.Read(ref options);

    /// <summary>Every SDK clock reads this, so tests control time.</summary>
    internal static TimeProvider Clock { get; set; } = TimeProvider.System;

    /// <summary>
    /// Sets process-wide defaults. <paramref name="configure"/> gets a copy of the current options, so only the properties
    /// it sets change; the copy is validated, then replaces the current options in one step.
    /// </summary>
    /// <example>
    /// <code>
    /// RudderStackAI.Configure(o =&gt; o.Analytics = new RudderClient(writeKey, new RudderConfig(dataPlaneUrl)));
    /// </code>
    /// </example>
    /// <param name="configure">Sets the options to change.</param>
    /// <exception cref="ArgumentException">An option is invalid (the message names it); nothing changed.</exception>
    public static void Configure(Action<AIOptions> configure)
    {
        ArgumentNullException.ThrowIfNull(configure);
        lock (ConfigureGate)
        {
            var previous = Options;
            var next = previous.Clone();
            configure(next);
            var validated = OptionsValidator.Validate(next);
            Volatile.Write(ref options, validated);

            if (!Equals(previous.OnError, validated.OnError)) ErrorReporter.Rearm();
            else if (!ReferenceEquals(previous.Classifier, validated.Classifier)) ErrorReporter.Rearm(ErrorKind.UserCallback);
            if (!ReferenceEquals(previous.Analytics, validated.Analytics))
            {
                Warnings.Rearm(Warnings.NoClient);
                Warnings.Rearm(Warnings.TrackFailed);
            }
        }
    }

    // Clears all process-wide SDK state so each test starts clean.
    internal static void ResetForTests()
    {
        Volatile.Write(ref options, new AIOptions());
        Clock = TimeProvider.System;
        ErrorReporter.ResetForTests();
        Warnings.ResetForTests();
        DebugLog.ResetForTests();
        UnicodeFold.ResetForTests();
    }
}
