using System.Text.Json;

namespace RudderStack.AI.TestKit;

/// <summary>The fixture step ops this test run can drive, and how a case's <c>config</c> is applied.</summary>
public sealed class OpRegistry
{
    private readonly Dictionary<string, (HashSet<string> Fields, Func<StepContext, JsonElement, Task> Handler, Func<JsonElement, string?>? Unsupported)> ops =
        new(StringComparer.Ordinal);

    internal Func<StepContext, JsonElement, Task>? ConfigApplier { get; private set; }

    /// <summary>
    /// Registers the handler of step op <paramref name="op"/>. <paramref name="supportedFields"/> lists every
    /// step field it honours (<c>op</c> and <c>kind</c> are implied); a case using any other field is skipped.
    /// <paramref name="unsupported"/> reads a step and returns why this handler cannot run it (an <c>api</c> value it does
    /// not drive), or null; the case is skipped with that reason.
    /// </summary>
    public void Register(string op, IReadOnlyCollection<string> supportedFields, Func<StepContext, JsonElement, Task> handler, Func<JsonElement, string?>? unsupported = null)
    {
        ArgumentNullException.ThrowIfNull(supportedFields);
        ArgumentNullException.ThrowIfNull(handler);
        if (!ops.TryAdd(op, ([.. supportedFields, "op", "kind"], handler, unsupported)))
        {
            throw new ArgumentException($"op {op} is already registered", nameof(op));
        }
    }

    /// <summary>
    /// Sets how a case's <c>config</c> object is applied (an empty object when the case has none); it runs
    /// first in every case. Without one, a case with a non-empty <c>config</c> fails.
    /// </summary>
    public void UseConfigApplier(Func<StepContext, JsonElement, Task> apply) =>
        ConfigApplier = apply ?? throw new ArgumentNullException(nameof(apply));

    internal (Func<StepContext, JsonElement, Task> Begin, Func<StepContext, JsonElement, IReadOnlyList<string>> Check)? ObjectExpectation { get; private set; }

    /// <summary>
    /// Handles cases whose <c>expected</c> is an object rather than an event list (the pause-segments fixture):
    /// <paramref name="begin"/> runs after the config is applied and before the steps; <paramref name="check"/> gets the
    /// finished case and <c>expected</c> and returns the differences it found.
    /// </summary>
    public void UseObjectExpectation(Func<StepContext, JsonElement, Task> begin, Func<StepContext, JsonElement, IReadOnlyList<string>> check) =>
        ObjectExpectation = (begin ?? throw new ArgumentNullException(nameof(begin)), check ?? throw new ArgumentNullException(nameof(check)));

    internal bool Has(string op) => ops.ContainsKey(op);

    internal string? Unsupported(string op, JsonElement step) => ops.TryGetValue(op, out var entry) ? entry.Unsupported?.Invoke(step) : null;

    internal bool Supports(string op, string field) => ops.TryGetValue(op, out var entry) && entry.Fields.Contains(field);

    internal Func<StepContext, JsonElement, Task>? HandlerOf(string op) => ops.TryGetValue(op, out var entry) ? entry.Handler : null;
}
