namespace RudderStack.AI;

public static partial class RudderStackAI
{
    /// <summary>
    /// Masks text with the built-in patterns, the ones that mask captured text: emails, phone numbers, payment cards, IP
    /// addresses, IDs and API keys or tokens become <c>[email]</c>, <c>[phone]</c>, <c>[card]</c>, <c>[ip]</c>,
    /// <c>[ssn]</c>, <c>[iban]</c> and <c>[secret]</c>. Use it on free text you send yourself, such as the properties of a
    /// declared tool event (<see cref="AIOptions.EventRules"/>): the SDK sends those as you return them. It ignores
    /// <see cref="AIOptions.Redact"/> and <see cref="AIOptions.RedactHook"/>.
    /// </summary>
    /// <example>
    /// <code>
    /// var note = RudderStackAI.MaskText("Reach me at jane@example.com"); // "Reach me at [email]"
    /// </code>
    /// </example>
    /// <param name="text">The text to mask.</param>
    /// <returns>
    /// The masked text, or <c>[redaction timed out]</c> when a pattern ran out of time (reported as
    /// <see cref="ErrorKind.RedactionTimeout"/>). <see langword="null"/> when the text is over 32,000 code points or masking
    /// failed (reported): do not send it.
    /// </returns>
    /// <exception cref="ArgumentNullException"><paramref name="text"/> is <see langword="null"/>.</exception>
    public static string? MaskText(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        return Redactor.TooLong(text) ? null : Redactor.MaskWith(RedactionRules.BuiltIn, text);
    }
}
