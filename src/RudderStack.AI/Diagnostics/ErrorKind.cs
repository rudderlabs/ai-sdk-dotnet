using System.Text.Json;
using System.Text.Json.Serialization;

namespace RudderStack.AI;

/// <summary>What failed, as passed to <see cref="AIOptions.OnError"/>. Serialised in snake_case, as in Node, Python and Go.</summary>
[JsonConverter(typeof(ErrorKindJsonConverter))]
public enum ErrorKind
{
    /// <summary>A failure in the SDK's own code, or a value it could not handle; your call is unaffected.</summary>
    Internal,

    /// <summary>A callback you configured (redaction hook, classifier, evaluator, event rule, credits) threw; the SDK used its documented fallback.</summary>
    UserCallback,

    /// <summary>Pause left the interaction unchanged; <see cref="ErrorInfo.Reason"/> is <c>in_callback</c> or <c>pricing_in_flight</c>.</summary>
    PauseRefused,

    /// <summary>Pricing changed during all three credits attempts; the credits were omitted.</summary>
    CreditsUnstable,

    /// <summary>A memory cap of <see cref="Limits"/> refused or dropped data.</summary>
    LimitReached,

    /// <summary>A redaction pattern ran out of time; the field was sent as <c>[redaction timed out]</c>.</summary>
    RedactionTimeout,

    /// <summary>A flush or shutdown gave up waiting.</summary>
    FlushTimeout,

    /// <summary>Your RudderStack client's own flush failed; the exception passed is your client's, unchanged.</summary>
    FlushFailed,

    /// <summary>The RudderStack client is too old for what the SDK asked of it.</summary>
    ClientOutdated,
}

internal static class ErrorKindExtensions
{
    /// <summary>The kind's snake_case name, as serialised.</summary>
    internal static string ToWire(this ErrorKind kind) => kind switch
    {
        ErrorKind.Internal => "internal",
        ErrorKind.UserCallback => "user_callback",
        ErrorKind.PauseRefused => "pause_refused",
        ErrorKind.CreditsUnstable => "credits_unstable",
        ErrorKind.LimitReached => "limit_reached",
        ErrorKind.RedactionTimeout => "redaction_timeout",
        ErrorKind.FlushTimeout => "flush_timeout",
        ErrorKind.FlushFailed => "flush_failed",
        ErrorKind.ClientOutdated => "client_outdated",
        _ => "internal",
    };
}

internal sealed class ErrorKindJsonConverter() : JsonStringEnumConverter<ErrorKind>(JsonNamingPolicy.SnakeCaseLower, allowIntegerValues: false);
