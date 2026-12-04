namespace RudderStack.AI;

/// <summary>Explicit identity and cookie inputs, as interactions and tracking calls take them.</summary>
internal readonly record struct IdentityInputs
{
    internal string? UserId { get; init; }
    internal string? AnonymousId { get; init; }
    internal IReadOnlyDictionary<string, string>? Cookies { get; init; }
    internal string? CookieHeader { get; init; }

    /// <summary>Overrides <see cref="AIOptions.IdentityFromCookies"/>.</summary>
    internal bool? IdentityFromCookies { get; init; }

    // Never the cookies or the Cookie header, which carry credentials.
    public override string ToString() => $"IdentityInputs {{ UserId = {UserId}, AnonymousId = {AnonymousId} }}";
}

/// <summary>The identity an interaction or tracking call uses.</summary>
/// <param name="UserId">Explicit, else the context's, else the cookie's for a visitor nobody identified.</param>
/// <param name="AnonymousId">Explicit, else the context's, else the cookie's; unset when none.</param>
/// <param name="SessionId">The cookie session, sent as <c>context.sessionId</c> unless the app's context sets one.</param>
internal readonly record struct ResolvedIdentity(string? UserId, string? AnonymousId, long? SessionId)
{
    /// <summary>The event's <c>anonymousId</c>: an event with neither ID is the system's (<c>ai_system</c>).</summary>
    internal string? EventAnonymousId => AnonymousId ?? (UserId is null ? RudderStackAI.SystemAnonymousId : null);
}

/// <summary>Resolves identity: explicit options, then the context's values, then cookies (when enabled).</summary>
internal static class IdentityResolver
{
    /// <summary>
    /// Explicit options win over <paramref name="context"/>, which wins over cookies (the options' own, else the context's).
    /// Empty strings are absent. The cookie <c>userId</c> is only a fallback for a visitor nobody identified: an explicit
    /// anonymous visitor never takes a (possibly stale) cookie <c>userId</c>. Never throws.
    /// </summary>
    internal static ResolvedIdentity Resolve(in IdentityInputs inputs, AIContextValues? context)
    {
        var own = inputs.Cookies is not null || !string.IsNullOrEmpty(inputs.CookieHeader);
        var header = own ? inputs.CookieHeader : context?.CookieHeader;
        var values = own ? inputs.Cookies : context?.Cookies;
        var given = values is not null || !string.IsNullOrEmpty(header);
        var enabled = inputs.IdentityFromCookies ?? context?.IdentityFromCookies ?? RudderStackAI.Options.IdentityFromCookies;

        CookieIdentity cookie = default;
        if (given && enabled)
        {
            try
            {
                cookie = Cookies.Parse(header, values);
            }
            catch (Exception ex)
            {
                ErrorReporter.Report(ErrorKind.Internal, "identity", ex);
            }
        }
        else if (given)
        {
            DebugLog.Write("IdentityFromCookies is off; cookies ignored");
        }

        var userId = NonEmpty(inputs.UserId) ?? NonEmpty(context?.UserId);
        var anonymousId = NonEmpty(inputs.AnonymousId) ?? NonEmpty(context?.AnonymousId);
        return new ResolvedIdentity(
            userId ?? (anonymousId is null ? cookie.UserId : null),
            anonymousId ?? cookie.AnonymousId,
            cookie.SessionId);
    }

    private static string? NonEmpty(string? value) => string.IsNullOrEmpty(value) ? null : value;
}
