namespace RudderStack.AI;

/// <summary>
/// What one captured value may still keep: the root counts itself, then each value the walk reaches, at every place it
/// appears (a shared object counts each time). Once spent, the walk stops and later values are left out.
/// </summary>
internal sealed class CaptureBudget(int total = CaptureBudget.MaxNodes)
{
    /// <summary>Values one captured value keeps at most.</summary>
    internal const int MaxNodes = 100_000;

    private int left = total - 1;

    /// <summary>Whether no value is left: a walk stops before it reads another.</summary>
    internal bool Spent => left <= 0;

    /// <summary>Whether the budget refused a value.</summary>
    internal bool Cut { get; private set; }

    /// <summary>Counts one more value; false once spent.</summary>
    internal bool Take()
    {
        if (left <= 0)
        {
            Cut = true;
            return false;
        }
        left--;
        return true;
    }
}
