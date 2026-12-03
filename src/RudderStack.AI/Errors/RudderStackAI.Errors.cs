namespace RudderStack.AI;

public static partial class RudderStackAI
{
    /// <summary>
    /// Classifies an exception exactly as an interaction ended by it would record it: <c>rate_limit</c>, <c>timeout</c>,
    /// <c>cancelled</c>, <c>auth_error</c>, <c>invalid_request</c>, <c>context_limit</c>, <c>connection_error</c>,
    /// <c>api_error</c>, or <c>app_error</c> when nothing in the exception chain comes from a provider. Use it for
    /// <see cref="LlmCall.ErrorType"/> when you instrument a provider by hand. Never throws.
    /// </summary>
    /// <param name="error">The exception; null classifies as <c>app_error</c>.</param>
    /// <returns>The spec <c>error_type</c>.</returns>
    public static string ClassifyError(Exception? error) => ErrorClassifier.Classify(error).ErrorType;

    /// <summary>
    /// Maps a provider or framework exception to a spec <c>error_type</c> without the <c>app_error</c> test: an exception
    /// that matches no category is <c>api_error</c>. Every HTTP 429 is <c>rate_limit</c>; 408 and 504 are
    /// <c>timeout</c>; a rejected request that did not fit the context window is <c>context_limit</c>. Never throws.
    /// </summary>
    /// <param name="error">The exception.</param>
    /// <returns>The spec <c>error_type</c>.</returns>
    public static string ErrorTypeForError(Exception? error)
    {
        var type = ClassifyError(error);
        return type == "app_error" ? "api_error" : type;
    }

    /// <summary>
    /// The <c>response_status</c> an exception ends an answer with: <c>timeout</c>, <c>cancelled</c> or <c>error</c>.
    /// Never throws.
    /// </summary>
    /// <param name="error">The exception.</param>
    /// <returns>The spec <c>response_status</c>.</returns>
    public static string StatusForError(Exception? error) => ErrorClassifier.StatusFor(ErrorTypeForError(error));
}
