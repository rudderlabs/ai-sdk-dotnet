namespace RudderStack.AI.ModelContextProtocol;

// Dictionary enumeration order changes when a removed slot is reused. Keep insertion age explicitly.
internal sealed class BoundedMap<T> : Dictionary<string, T>, IDictionary<string, T>
{
    private readonly LinkedList<string> age = new();
    private readonly Dictionary<string, LinkedListNode<string>> nodes = new(StringComparer.Ordinal);
    internal BoundedMap() : base(StringComparer.Ordinal) { }
    public new T this[string key]
    {
        get => base[key];
        set { if (!ContainsKey(key)) nodes[key] = age.AddLast(key); base[key] = value; }
    }
    public new bool Remove(string key)
    {
        if (nodes.Remove(key, out var node)) age.Remove(node);
        return base.Remove(key);
    }
    public new bool Remove(string key, out T value)
    {
        var found = TryGetValue(key, out value!);
        if (found) Remove(key);
        return found;
    }
    public new void Clear() { base.Clear(); age.Clear(); nodes.Clear(); }
    internal string Oldest => age.First!.Value;
    internal void Bound(int max) { while (Count > max) Remove(Oldest); }
    T IDictionary<string, T>.this[string key] { get => this[key]; set => this[key] = value; }
}
