namespace RudderStack.AI;

/// <summary>An error the SDK raises itself (a cap, a timeout); its message holds no user data.</summary>
public class RudderStackAIException : Exception
{
    /// <summary>Creates an <see cref="ErrorKind.Internal"/> error.</summary>
    public RudderStackAIException()
    {
    }

    /// <summary>Creates an <see cref="ErrorKind.Internal"/> error.</summary>
    /// <param name="message">What failed, without user data.</param>
    public RudderStackAIException(string message)
        : base(message)
    {
    }

    /// <summary>Creates an <see cref="ErrorKind.Internal"/> error.</summary>
    /// <param name="message">What failed, without user data.</param>
    /// <param name="innerException">The underlying exception.</param>
    public RudderStackAIException(string message, Exception? innerException)
        : base(message, innerException)
    {
    }

    /// <summary>Creates an error of the given kind.</summary>
    /// <param name="kind">The failure kind.</param>
    /// <param name="message">What failed, without user data.</param>
    /// <param name="innerException">The underlying exception, if any.</param>
    public RudderStackAIException(ErrorKind kind, string message, Exception? innerException = null)
        : base(message, innerException) => Kind = kind;

    /// <summary>The failure kind.</summary>
    public ErrorKind Kind { get; }
}
