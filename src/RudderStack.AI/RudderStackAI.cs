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

    // Clears all process-wide SDK state so each test starts clean; empty until the SDK holds state.
    internal static void ResetForTests()
    {
    }
}
