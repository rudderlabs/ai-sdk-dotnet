namespace RudderStack.AI;

/// <summary>
/// Debug lines, written only while <c>RUDDERSTACK_AI_DEBUG</c> is non-empty (read on every call). An exception is
/// named by its type only: its message, <c>ToString()</c> or payload can hold credentials or response bodies.
/// </summary>
internal static class DebugLog
{
    internal const string EnvironmentVariable = "RUDDERSTACK_AI_DEBUG";
    private const string Prefix = "[rudderstack-ai] ";

    /// <summary>Where debug lines go (stderr); tests replace it.</summary>
    internal static Action<string> Sink { get; set; } = WriteToStderr;

    internal static bool Enabled => !string.IsNullOrEmpty(Environment.GetEnvironmentVariable(EnvironmentVariable));

    internal static void Write(string message)
    {
        if (Enabled) Emit(Sink, message);
    }

    /// <summary>Writes <paramref name="message"/> followed by the exception's type, never its text.</summary>
    internal static void Write(string message, Exception? error)
    {
        if (Enabled) Emit(Sink, $"{message} ({TypeName(error)})");
    }

    /// <summary>Namespace-qualified type name; reads no member the exception could override.</summary>
    internal static string TypeName(Exception? error)
    {
        if (error is null) return "none";
        var type = error.GetType();
        return type.Namespace is null ? type.Name : $"{type.Namespace}.{type.Name}";
    }

    /// <summary>Writes one prefixed line; a sink that throws is ignored, as logging must never be the failure.</summary>
    internal static void Emit(Action<string> sink, string message)
    {
        try
        {
            sink(Prefix + message);
        }
        catch (Exception)
        {
            // Nowhere left to report it.
        }
    }

    internal static void WriteToStderr(string line) => Console.Error.WriteLine(line);

    internal static void ResetForTests() => Sink = WriteToStderr;
}
