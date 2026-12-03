namespace RudderStack.AI;

public static partial class RudderStackAI
{
    /// <summary>The <see cref="UseContext(AIContextValues)"/> values in force on this flow, merged over enclosing scopes; <see langword="null"/> outside any.</summary>
    public static AIContextValues? CurrentContext => Ambient.Context.Value;

    /// <summary>
    /// Sets request-wide defaults for the code that follows on this flow, the code it awaits and the tasks it starts, until
    /// the returned scope is disposed. Values left <see langword="null"/> or empty inherit from an enclosing scope; a set
    /// <see cref="AIContextValues.Context"/> replaces the enclosing one. Of the cookies, only the RudderStack JavaScript SDK's
    /// are kept. Never throws: values the SDK cannot read are left out.
    /// </summary>
    /// <remarks>
    /// Call it in the code that runs the work, not inside an <see langword="async"/> helper: a value set in an async method
    /// does not flow back to its caller.
    /// </remarks>
    /// <example>
    /// <code>
    /// using (RudderStackAI.UseContext(new() { UserId = user.Id, CookieHeader = request.Headers.Cookie }))
    /// {
    ///     await HandleAsync();
    /// }
    /// </code>
    /// </example>
    /// <param name="values">The defaults to set.</param>
    /// <returns>The scope; disposing it restores the values in force before the call.</returns>
    public static IDisposable UseContext(AIContextValues values)
    {
        var outer = Ambient.Context.Value;
        AIContextValues? merged;
        try
        {
            merged = Merge(outer, values ?? new AIContextValues());
        }
        catch (Exception ex)
        {
            ErrorReporter.Report(ErrorKind.Internal, "UseContext", ex);
            merged = outer;
        }
        Ambient.Context.Value = merged;
        return new ContextScope(outer);
    }

    // Unset, null and empty values inherit (empty IDs would fail the spec); only the RudderStack cookies are kept.
    private static AIContextValues Merge(AIContextValues? outer, AIContextValues values)
    {
        outer ??= new AIContextValues();
        return new AIContextValues
        {
            UserId = Inherit(values.UserId, outer.UserId),
            AnonymousId = Inherit(values.AnonymousId, outer.AnonymousId),
            ConversationId = Inherit(values.ConversationId, outer.ConversationId),
            Feature = Inherit(values.Feature, outer.Feature),
            AccountId = Inherit(values.AccountId, outer.AccountId),
            OnBehalfOf = Inherit(values.OnBehalfOf, outer.OnBehalfOf),
            Surface = Inherit(values.Surface, outer.Surface),
            AgentVersion = Inherit(values.AgentVersion, outer.AgentVersion),
            Variant = Inherit(values.Variant, outer.Variant),
            Analytics = values.Analytics ?? outer.Analytics,
            Context = values.Context ?? outer.Context,
            Cookies = Cookies.RudderStackOnly(values.CookieHeader, values.Cookies) ?? outer.Cookies,
            Disconnected = values.Disconnected ?? outer.Disconnected,
            IdentityFromCookies = values.IdentityFromCookies ?? outer.IdentityFromCookies,
        };
    }

    private static string? Inherit(string? value, string? outer) => string.IsNullOrEmpty(value) ? outer : value;

    private sealed class ContextScope(AIContextValues? previous) : IDisposable
    {
        private int disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref disposed, 1) == 0) Ambient.Context.Value = previous;
        }
    }
}
