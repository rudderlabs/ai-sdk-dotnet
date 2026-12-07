using System.Text.RegularExpressions;
using static RudderStack.AI.Check.Json;
using static RudderStack.AI.Check.Python;

namespace RudderStack.AI.Check;

internal static partial class WhatChanges
{
    private static readonly HashSet<string> Drop = ["messageId", "timestamp", "originalTimestamp", "sentAt", "receivedAt", "_metadata"];
    [GeneratedRegex(@"(^|_)(id|ID)\z|Id\z|[a-z0-9]ID\z|^on_behalf_of\z|[eE]mail", RegexOptions.CultureInvariant)]
    private static partial Regex IdKeyRegex();
    [GeneratedRegex("[^ \\t\\n\\r\\f\\v@\"]+@[^ \\t\\n\\r\\f\\v@\"]+\\.[A-Za-z0-9_]+", RegexOptions.CultureInvariant)]
    private static partial Regex EmailRegex();
    [GeneratedRegex(@"^(interaction_id|conversation_id|parent_interaction_id|trace_id|anonymousId|anonymous_id|sessionId)\z|_ms\z|[Ll]atency|[Dd]uration|At\z|_at\z|[Tt]imestamp|(^|_)time\z|Time(UnixNano)?\z", RegexOptions.CultureInvariant)]
    private static partial Regex VaryRegex();
    [GeneratedRegex(@"At\z|_at\z|[Tt]imestamp|(^|_)time\z|Time(UnixNano)?\z", RegexOptions.CultureInvariant)]
    private static partial Regex TimeKeyRegex();
    private static string RowKey(Dictionary<string, object?> m)
    {
        var name = Text(Get(m, "event"));
        if (Events.IsClientEvent(m, [name]) || (name == "ai_limit_reached" && Is(Get(Obj(Get(m, "properties")), "source"), "client"))) return name + " (browser)";
        var sdk = Events.IsSdkName(Get(Events.Wrapper(m), "name"));
        var reserved = Events.AiName(name);
        if (sdk && !reserved) return name + " (AI SDK)";
        return name + (!sdk && reserved ? " (legacy)" : "");
    }
    private static object? Redact(object? value, string key = "")
    {
        var scalar = value != null && value is not Dictionary<string, object?> && value is not List<object?>;
        if (key == "traits" || (scalar && (IdKeyRegex().IsMatch(key) || TimeKeyRegex().IsMatch(key)))) return $"<{key}>";
        if (value is Dictionary<string, object?> m) return m.ToDictionary(p => p.Key, p => Redact(p.Value, p.Key));
        if (value is List<object?> a) return a.Select(v => Redact(v, key)).ToList();
        return value is string s ? EmailRegex().Replace(s, "<email>") : value;
    }
    private static object? Shown(Dictionary<string, object?> m) => Redact(m.Where(p => !Drop.Contains(p.Key)).ToDictionary(p => p.Key, p => p.Value));
    private static object? Norm(object? value, string key = "", bool field = true)
    {
        if (VaryRegex().IsMatch(key) || IdKeyRegex().IsMatch(key) || key == "traits") return TypeName(value);
        if (value is Dictionary<string, object?> m) return m.ToDictionary(p => p.Key, p => Norm(p.Value, p.Key));
        if (value is List<object?> a)
        {
            var items = a.Select(v => Norm(v, key, false)).ToList();
            return key != "argument_keys" || !field ? items : [.. items.OrderBy(v => Dumps(v), CodePointComparer)];
        }
        return Redact(value, key);
    }
    private static Dictionary<string, string> Fields(Dictionary<string, object?> m, string prefix = "", Dictionary<string, string>? output = null)
    {
        output ??= [];
        foreach (var (k, v) in m)
        {
            if (prefix.Length == 0 && Drop.Contains(k)) continue;
            var path = prefix + k.Replace("\\", "\\\\", StringComparison.Ordinal).Replace(".", "\\.", StringComparison.Ordinal);
            if (v is Dictionary<string, object?> nested && nested.Count > 0 && k != "traits") Fields(nested, path + ".", output);
            else output[path] = Dumps(Norm(v, k));
        }
        return output;
    }
    private static bool SameFields(Dictionary<string, string> x, Dictionary<string, string> y) => x.Count == y.Count && x.All(p => y.GetValueOrDefault(p.Key) == p.Value);
    private static List<string> Diff(Dictionary<string, string> b, Dictionary<string, string> a) =>
        [.. Sorted(a.Keys.Where(k => !b.ContainsKey(k))).Select(k => "+ " + k),
         .. Sorted(b.Keys.Where(k => !a.ContainsKey(k))).Select(k => "- " + k),
         .. Sorted(b.Keys.Where(k => a.ContainsKey(k) && b[k] != a[k])).Select(k => $"~ {k} ({b[k]} -> {a[k]})")];
    private static Dictionary<string, List<Dictionary<string, object?>>> Group(List<Dictionary<string, object?>> messages)
    {
        var output = new Dictionary<string, List<Dictionary<string, object?>>>();
        foreach (var original in Tracks(messages))
        {
            var m = original;
            if (Get(m, "properties") is Dictionary<string, object?> props && props.ContainsKey("otlp"))
            {
                m = new(original) { ["properties"] = props.Where(p => p.Key != "otlp").ToDictionary(p => p.Key, p => p.Value) };
            }
            var key = RowKey(m);
            if (!output.TryGetValue(key, out var row)) output[key] = row = [];
            row.Add(m);
        }
        return output;
    }
    internal static int Run(List<Dictionary<string, object?>> before, List<Dictionary<string, object?>> after, Action<string> print)
    {
        var fieldCache = new Dictionary<Dictionary<string, object?>, Dictionary<string, string>>();
        Dictionary<string, string> CachedFields(Dictionary<string, object?> message)
        {
            if (!fieldCache.TryGetValue(message, out var fields)) fieldCache[message] = fields = Fields(message);
            return fields;
        }
        var byB = Group(before);
        var byA = Group(after);
        print("| Event | Status | Before | After |\n|---|---|---|---|");
        var changed = new List<(string Name, List<string> Lines, Dictionary<string, object?> B, Dictionary<string, object?> A)>();
        foreach (var name in Sorted(byB.Keys.Concat(byA.Keys).Distinct()))
        {
            var b = byB.GetValueOrDefault(name) ?? [];
            var a = byA.GetValueOrDefault(name) ?? [];
            string status;
            if (b.Count == 0)
            {
                status = "new";
            }
            else if (a.Count == 0)
            {
                status = "removed";
            }
            else
            {
                var lines = new List<string>();
                var restB = new List<Dictionary<string, object?>>(b);
                var restA = new List<Dictionary<string, object?>>();
                foreach (var m in a)
                {
                    var twin = restB.FindIndex(o => SameFields(CachedFields(o), CachedFields(m)));
                    if (twin < 0) restA.Add(m);
                    else restB.RemoveAt(twin);
                }
                var pairs = new List<(Dictionary<string, object?> B, Dictionary<string, object?> A)>();
                for (var i = 0; i < Math.Min(restB.Count, restA.Count); i++) pairs.Add((restB[i], restA[i]));
                pairs.AddRange(restA.Skip(restB.Count).Select(m => (b[0], m)));
                pairs.AddRange(restB.Skip(restA.Count).Select(m => (m, a[0])));
                var example = (B: b[0], A: a[0]);
                foreach (var pair in pairs)
                {
                    var diff = Diff(CachedFields(pair.B), CachedFields(pair.A));
                    if (diff.Count > 0 && lines.Count == 0) example = pair;
                    lines.AddRange(diff.Where(line => !lines.Contains(line)));
                }
                status = lines.Count > 0 || b.Count != a.Count ? "changed" : "unchanged";
                if (status == "changed") changed.Add((name, lines, example.B, example.A));
            }
            print($"| `{name}` | {status} | {b.Count} | {a.Count} |");
        }
        foreach (var (name, lines, b, a) in changed)
        {
            print($"\n#### `{name}`\n\nDiffering fields: {(lines.Count > 0 ? string.Join(", ", lines) : "count only")}\n");
            print("Before:\n```json\n" + Dumps(Shown(b), 2) + "\n```");
            print("After:\n```json\n" + Dumps(Shown(a), 2) + "\n```");
        }
        return 0;
    }
}
