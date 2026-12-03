using System.Text.Json;

namespace RudderStack.AI.TestKit;

/// <summary>An error built from a fixture error object (<c>classify-errors-v0.1.json</c>), carrying its fields as evidence.</summary>
public sealed class FixtureException : Exception, IErrorEvidence
{
    private FixtureException(JsonElement e, FixtureException? cause)
        : base(StringOf(e, "message") ?? "", cause)
    {
        Name = StringOf(e, "name");
        Status = IntOf(e, "status");
        Code = StringOf(e, "code");
        Errno = IntOf(e, "errno");
        Body = ElementOf(e, "body");
        Error = ElementOf(e, "error");
        Cause = cause;
        LastError = ElementOf(e, "lastError") is { } last ? FromJson(last) : null;
    }

    /// <summary>The error class name (<c>name</c>).</summary>
    public string? Name { get; }

    /// <summary>The HTTP status (<c>status</c>).</summary>
    public int? Status { get; }

    /// <summary>The provider or OS error code (<c>code</c>).</summary>
    public string? Code { get; }

    /// <summary>The OS error number (<c>errno</c>).</summary>
    public int? Errno { get; }

    /// <summary>The provider response body (<c>body</c>).</summary>
    public JsonElement? Body { get; }

    /// <summary>A nested provider error object (<c>error</c>).</summary>
    public JsonElement? Error { get; }

    /// <summary>The chained cause (<c>cause</c>), also the <see cref="Exception.InnerException"/>.</summary>
    public FixtureException? Cause { get; }

    /// <summary>A retry wrapper's last attempt (<c>lastError</c>), not chained as the inner exception.</summary>
    public FixtureException? LastError { get; }

    Exception? IErrorEvidence.Cause => Cause;

    Exception? IErrorEvidence.LastError => LastError;

    /// <summary>Builds the error, and recursively its <c>cause</c> and <c>lastError</c>; <c>message</c> becomes <see cref="Exception.Message"/> (empty when absent).</summary>
    public static FixtureException FromJson(JsonElement error) =>
        new(error, ElementOf(error, "cause") is { } cause ? FromJson(cause) : null);

    private static string? StringOf(JsonElement e, string key) =>
        e.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static int? IntOf(JsonElement e, string key) =>
        e.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetInt32() : null;

    private static JsonElement? ElementOf(JsonElement e, string key) =>
        e.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.Object ? v.Clone() : null;
}
