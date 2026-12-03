using System.Text.Json;

namespace RudderStack.AI.TestKit;

/// <summary>The fixture step ops this test run can drive, and how a case's <c>config</c> is applied.</summary>
public sealed class OpRegistry
{
    private readonly Dictionary<string, (HashSet<string> Fields, Func<StepContext, JsonElement, Task> Handler)> ops =
        new(StringComparer.Ordinal);

    internal Func<StepContext, JsonElement, Task>? ConfigApplier { get; private set; }

    /// <summary>
    /// Registers the handler of step op <paramref name="op"/>. <paramref name="supportedFields"/> lists every
    /// step field it honours (<c>op</c> and <c>kind</c> are implied); a case using any other field is skipped.
    /// </summary>
    public void Register(string op, IReadOnlyCollection<string> supportedFields, Func<StepContext, JsonElement, Task> handler)
    {
        ArgumentNullException.ThrowIfNull(supportedFields);
        ArgumentNullException.ThrowIfNull(handler);
        if (!ops.TryAdd(op, ([.. supportedFields, "op", "kind"], handler)))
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

    internal bool Has(string op) => ops.ContainsKey(op);

    internal bool Supports(string op, string field) => ops.TryGetValue(op, out var entry) && entry.Fields.Contains(field);

    internal Func<StepContext, JsonElement, Task>? HandlerOf(string op) => ops.TryGetValue(op, out var entry) ? entry.Handler : null;
}
