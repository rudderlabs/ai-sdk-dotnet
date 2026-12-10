using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Frozen;
using System.Globalization;
using System.Numerics;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization.Metadata;
using System.Text.RegularExpressions;

namespace RudderStack.AI;

/// <summary>
/// Copies app values into plain JSON for events, never throwing. A value that refers back to an object on its own path
/// (a cycle) or sits deeper than <see cref="MaxDepth"/> levels is left out (its key or array element is dropped).
/// <para>
/// Contract (the .NET analogue of <c>toJSON</c>/<c>MarshalJSON</c>/<c>model_dump</c>): <see cref="JsonNode"/> and
/// <see cref="JsonElement"/> are already JSON; dictionaries and enumerables are walked; other objects are walked through
/// their <see cref="JsonSerializerOptions.Default"/> contract (public properties, <c>[JsonPropertyName]</c>,
/// <c>[JsonIgnore]</c>); a type with its own converter is serialised once with System.Text.Json and the result walked.
/// Any throw yields <c>null</c> for that value only. Dates are ISO 8601 UTC with milliseconds; <see cref="BigInteger"/>
/// and <see cref="decimal"/> values a <see cref="double"/> cannot hold exactly are strings; delegates, types and tasks
/// are left out like functions (<c>null</c> in arrays); streams are dropped.
/// </para>
/// </summary>
internal static partial class ValueCapture
{
    /// <summary>Container levels kept, counted from the captured value (or an app map) as level 1.</summary>
    internal const int MaxDepth = 64;

    // Content capture's bound, as in every SDK: a graph of shared references can't take minutes. Left-out cycle edges
    // count too, so a map of mostly back-references can lose the values after them.
    private const int AppMapWorkLimit = CaptureBudget.MaxNodes;

    private static readonly FrozenSet<string> PayloadKeys = FrozenSet.ToFrozenSet(["data", "bytes", "base64", "b64_json"], StringComparer.Ordinal);
    private static readonly FrozenSet<string> MediaKeys =
        FrozenSet.ToFrozenSet(["mime_type", "mimeType", "media_type", "mediaType", "source_type"], StringComparer.Ordinal);
    private static readonly FrozenSet<string> MediaTypes = FrozenSet.ToFrozenSet(
        ["image", "audio", "video", "document", "file", "media", "blob", "image-data", "file-data", "input_audio", "input_image", "input_file"],
        StringComparer.Ordinal);

    private static readonly ConcurrentDictionary<Type, Shape> Shapes = new();
    private static readonly ConcurrentDictionary<Type, (PropertyInfo? Key, PropertyInfo? Value)> Pairs = new();

    private enum Outcome
    {
        Kept,

        // Left out of objects, null in arrays (functions, types).
        Undefined,

        // Left out everywhere (bytes, streams, cycles, past the depth or budget).
        Dropped,
    }

    private enum Kind
    {
        Serialize,
        Dictionary,
        Pairs,
        Enumerable,
        Properties,
        Failed,
    }

    /// <summary>
    /// Content capture of one value within <paramref name="budget"/>: as <see cref="TryCapture"/>, with <c>null</c> also
    /// for a value left out.
    /// </summary>
    internal static JsonNode? Capture(object? value, CaptureBudget budget, CaptureReport? report = null) =>
        TryCapture(value, budget, out var node, report) ? node : null;

    /// <summary>
    /// Content capture of one value: <paramref name="budget"/> bounds the values kept, and inline binary is removed (bytes
    /// and streams dropped, <c>data:</c> URIs cut to <c>data:&lt;media type&gt;</c>, media objects lose <c>data</c>,
    /// <c>bytes</c>, <c>base64</c> and <c>b64_json</c>). False when the value itself is left out. App serializers run at
    /// most once per object per <paramref name="report"/> (a new report when null). <paramref name="depth"/> is the level
    /// the value sits at inside a captured field (0 for the field itself), so it keeps only the levels left below it.
    /// </summary>
    internal static bool TryCapture(object? value, CaptureBudget budget, out JsonNode? node, CaptureReport? report = null, int depth = 0)
    {
        ArgumentNullException.ThrowIfNull(budget);
        try
        {
            var result = new Walker(report ?? new CaptureReport(), budget, content: true).Walk(value, depth);
            node = result.Node;
            return result.Outcome == Outcome.Kept;
        }
        catch (Exception ex)
        {
            ErrorReporter.Report(ErrorKind.Internal, "content capture", ex);
            node = null;
            return false;
        }
    }

    /// <summary>
    /// A map the app passes (context, custom properties): each entry whose key <paramref name="keep"/> accepts, read only
    /// then, walked with the map as level 1. Cycles and depth apply, and at most <see cref="CaptureBudget.MaxNodes"/>
    /// values are kept, the map's own values included; no binary stripping. App serializers run at most once per object
    /// per <paramref name="report"/> (a new report when null), as in content.
    /// </summary>
    internal static JsonObject AppMap(IEnumerable<KeyValuePair<string, object?>>? map, Func<string, bool>? keep = null, CaptureReport? report = null)
    {
        var result = new JsonObject();
        if (map is null) return result;
        try
        {
            // One more: a budget counts its root, and the map itself is not one of the values.
            var budget = new CaptureBudget(AppMapWorkLimit + 1);
            var walker = new Walker(report ?? new CaptureReport(), budget, content: false);
            walker.Enter(map);
            using var entries = map.GetEnumerator();
            // Checked before moving on, as a lazy map reads an entry when it gets there: none past the bound is read.
            while (!budget.Spent && entries.MoveNext())
            {
                var (key, value) = entries.Current;
                if (keep is not null && !keep(key)) continue;
                budget.Take();
                var entry = walker.Walk(value, 1);
                if (entry.Outcome == Outcome.Kept) result[key] = entry.Node;
            }
        }
        catch (Exception ex)
        {
            ErrorReporter.Report(ErrorKind.Internal, "app value capture", ex);
        }
        return result;
    }

    [GeneratedRegex(@"^[dD][aA][tT][aA]:([a-zA-Z0-9!#$&^_.+-]+/[a-zA-Z0-9!#$&^_.+-]+)?(;[^,]*)?,", RegexOptions.CultureInvariant)]
    private static partial Regex DataUri();

    private static Shape ShapeOf(Type type)
    {
        JsonTypeInfo info;
        try
        {
            info = JsonSerializerOptions.Default.GetTypeInfo(type);
        }
        catch (Exception)
        {
            return new Shape(Kind.Failed, null);
        }
        return info.Kind switch
        {
            JsonTypeInfoKind.Dictionary => new Shape(typeof(IDictionary).IsAssignableFrom(type) ? Kind.Dictionary : Kind.Pairs, info),
            JsonTypeInfoKind.Enumerable when typeof(IEnumerable).IsAssignableFrom(type) => new Shape(Kind.Enumerable, info),
            // A property converter or extension data changes the JSON: let System.Text.Json write the whole object.
            JsonTypeInfoKind.Object when info.Properties.All(p => p.CustomConverter is null && !p.IsExtensionData) => new Shape(Kind.Properties, info),
            _ => new Shape(Kind.Serialize, info),
        };
    }

    private static string? KeyText(object? key) => key switch
    {
        string s => s,
        bool b => b ? "true" : "false",
        Enum e => e.ToString(),
        char or Guid or sbyte or byte or short or ushort or int or uint or long or ulong or float or double or decimal or BigInteger =>
            Convert.ToString(key, CultureInfo.InvariantCulture),
        _ => null,
    };

    private static string? AsString(object? value) => value switch
    {
        string s => s,
        JsonElement { ValueKind: JsonValueKind.String } e => e.GetString(),
        JsonValue v when v.TryGetValue<string>(out var s) => s,
        _ => null,
    };

    private static bool IsMedia(JsonObject o) =>
        o.Any(p => MediaKeys.Contains(p.Key)) || (AsString(o["type"]) is { } type && MediaTypes.Contains(type));

    // A serialised Node.js Buffer: { "type": "Buffer", "data": [0..255, ...] }.
    private static bool IsBuffer(JsonObject o) =>
        AsString(o["type"]) == "Buffer" && o["data"] is JsonArray data && data.All(IsByte);

    private static bool IsByte(JsonNode? n) =>
        n is JsonValue v && (v.TryGetValue<long>(out var l) ? l is >= 0 and <= 255 : v.TryGetValue<double>(out var d) && d is >= 0 and <= 255 && Math.Floor(d) == d);

    private static string Iso(DateTime utc) => utc.ToString("yyyy'-'MM'-'dd'T'HH':'mm':'ss'.'fff'Z'", CultureInfo.InvariantCulture);

    // Exactly representable as a double: sent as a number, as JSON has it; otherwise as its decimal string.
    private static JsonValue Exact(decimal m)
    {
        var d = (double)m;
        return decimal.TryParse(d.ToString("R", CultureInfo.InvariantCulture), NumberStyles.Float, CultureInfo.InvariantCulture, out var back) && back == m
            ? JsonValue.Create(d)
            : JsonValue.Create(m.ToString(CultureInfo.InvariantCulture));
    }

    private static readonly BigInteger MaxSafeInteger = (BigInteger)1 << 53;

    private static JsonValue Exact(BigInteger b) =>
        BigInteger.Abs(b) <= MaxSafeInteger ? JsonValue.Create((long)b) : JsonValue.Create(b.ToString(CultureInfo.InvariantCulture));

    private static JsonValue? Number(double d) => double.IsFinite(d) ? JsonValue.Create(d) : null;

    private sealed record Shape(Kind Kind, JsonTypeInfo? Info);

    private readonly record struct Result(JsonNode? Node, Outcome Outcome);

    // An object's key and value; for a property (Info set) Value is its owner, read lazily, once per report.
    private readonly record struct Entry(string? Key, object? Value, JsonTypeInfo? Info = null, int Index = -1);

    private sealed class Walker(CaptureReport report, CaptureBudget budget, bool content)
    {
        private static readonly Result Dropped = new(null, Outcome.Dropped);
        private static readonly Result Undefined = new(null, Outcome.Undefined);

        private readonly HashSet<object> path = new(ReferenceEqualityComparer.Instance);

        internal void Enter(object root) => path.Add(root);

        internal Result Walk(object? value, int depth)
        {
            switch (value)
            {
                case null: return Kept(null);
                case string s: return Kept(Text(s));
                case bool b: return Kept(JsonValue.Create(b));
                case char c: return Kept(Text(new string(c, 1)));
                case sbyte or byte or short or ushort or int or uint or long: return Kept(JsonValue.Create(Convert.ToInt64(value, CultureInfo.InvariantCulture)));
                case ulong u: return Kept(JsonValue.Create(u));
                // float and Half keep their own shortest text, as System.Text.Json writes them; widening adds digits.
                case float f: return Kept(float.IsFinite(f) ? JsonValue.Create(f) : null);
                case double d: return Kept(Number(d));
                case Half h: return Kept(Half.IsFinite(h) ? JsonValue.Create(double.Parse(h.ToString(CultureInfo.InvariantCulture), CultureInfo.InvariantCulture)) : null);
                case decimal m: return Kept(Exact(m));
                case BigInteger big: return Kept(Exact(big));
                case Int128 i: return Kept(Exact(i));
                case UInt128 i: return Kept(Exact(i));
                case DateTime dt: return Kept(JsonValue.Create(Iso(dt.Kind == DateTimeKind.Local ? dt.ToUniversalTime() : dt)));
                case DateTimeOffset dto: return Kept(JsonValue.Create(Iso(dto.UtcDateTime)));
                case JsonElement e: return Unreadable(() => Element(e, depth));
                case JsonNode n: return Unreadable(() => Node(n, depth));
                case Stream: return Dropped;
                case Delegate or MemberInfo or Task: return Undefined;
                case byte[] or Memory<byte> or ReadOnlyMemory<byte> or ArraySegment<byte> when content: return Dropped;
                default: break;
            }

            var shape = Shapes.GetOrAdd(value.GetType(), ShapeOf);
            if (shape.Kind == Kind.Failed) return Kept(null);
            var identity = !value.GetType().IsValueType;
            // Value types with their own converter (enums, Guid, TimeSpan...) are leaves.
            if (shape.Kind == Kind.Serialize && !identity) return Serialized(value, shape.Info!, depth);
            if (depth >= MaxDepth || (identity && path.Contains(value))) return Dropped;
            if (identity) path.Add(value);
            try
            {
                return shape.Kind switch
                {
                    Kind.Serialize => Serialized(value, shape.Info!, depth),
                    Kind.Dictionary => Object(DictionaryEntries((IDictionary)value), depth),
                    Kind.Pairs => Object(PairEntries((IEnumerable)value), depth),
                    Kind.Enumerable => Array((IEnumerable)value, depth),
                    _ => Object(PropertyEntries(value, shape.Info!), depth),
                };
            }
            catch (Exception)
            {
                // App code (an enumerator, a dictionary) threw: null for this value only.
                return Kept(null);
            }
            finally
            {
                if (identity) path.Remove(value);
            }
        }

        // A lone-surrogate string or a disposed document throws InvalidOperationException on read: null for this value only.
        private static Result Unreadable(Func<Result> read)
        {
            try
            {
                return read();
            }
            catch (InvalidOperationException)
            {
                return Kept(null);
            }
        }

        private static Result Kept(JsonNode? node) => new(node, Outcome.Kept);

        private JsonValue Text(string s)
        {
            if (content && s.StartsWith("data:", StringComparison.OrdinalIgnoreCase) && DataUri().Match(s) is { Success: true } uri)
            {
                return JsonValue.Create("data:" + uri.Groups[1].Value);
            }
            return JsonValue.Create(s);
        }

        // The serializer's output sits one level below the value, as in Node.js.
        private Result Serialized(object value, JsonTypeInfo info, int depth) =>
            report.Serialize(value, info) is { } element ? Element(element, depth + 1) : Kept(null);

        private Result Element(JsonElement e, int depth)
        {
            switch (e.ValueKind)
            {
                case JsonValueKind.String:
                    return Kept(Text(e.GetString()!));
                case JsonValueKind.Number:
                    if (e.TryGetInt64(out var l)) return Kept(JsonValue.Create(l));
                    if (e.TryGetUInt64(out var u)) return Kept(JsonValue.Create(u));
                    return Kept(e.TryGetDouble(out var d) ? Number(d) : null);
                case JsonValueKind.True or JsonValueKind.False:
                    return Kept(JsonValue.Create(e.GetBoolean()));
                case JsonValueKind.Object:
                    return depth >= MaxDepth ? Dropped : Object(ElementEntries(e), depth);
                case JsonValueKind.Array:
                    return depth >= MaxDepth ? Dropped : Array(e.EnumerateArray(), depth);
                default:
                    return Kept(null);
            }
        }

        private Result Node(JsonNode n, int depth)
        {
            switch (n)
            {
                case JsonObject o:
                    return depth >= MaxDepth ? Dropped : Object(NodeEntries(o), depth);
                case JsonArray a:
                    return depth >= MaxDepth ? Dropped : Array(a, depth);
                default:
                    if (n.AsValue().TryGetValue<JsonElement>(out var element)) return Element(element, depth);
                    try
                    {
                        return Element(JsonSerializer.SerializeToElement(n), depth);
                    }
                    catch (Exception)
                    {
                        return Kept(null);
                    }
            }
        }

        private Result Array(IEnumerable items, int depth)
        {
            var a = new JsonArray();
            var enumerator = items.GetEnumerator();
            try
            {
                while (enumerator.MoveNext())
                {
                    if (!budget.Take()) break;
                    var item = Walk(enumerator.Current, depth + 1);
                    if (item.Outcome == Outcome.Kept) a.Add(item.Node);
                    else if (item.Outcome == Outcome.Undefined) a.Add(null);
                }
            }
            finally
            {
                (enumerator as IDisposable)?.Dispose();
            }
            return Kept(a);
        }

        private Result Object(IEnumerable<Entry> entries, int depth)
        {
            var o = new JsonObject();
            var cut = false;
            // A media or Buffer marker among the entries the budget left out: the payload goes too.
            var marked = false;
            foreach (var entry in entries)
            {
                if (cut)
                {
                    marked |= Marks(entry);
                    continue;
                }
                if (!budget.Take())
                {
                    if (!content) break;
                    cut = true;
                    marked = Marks(entry) || AsString(o["type"]) == "Buffer";
                    continue;
                }
                if (entry.Key is null) continue;
                if (!TryRead(entry, out var value))
                {
                    o[entry.Key] = null;
                    continue;
                }
                if (entry.Info?.Properties[entry.Index].ShouldSerialize is { } should && !should(entry.Value!, value)) continue;
                var item = Walk(value, depth + 1);
                if (item.Outcome == Outcome.Kept) o[entry.Key] = item.Node;
            }
            if (!content) return Kept(o);
            if (IsBuffer(o)) return Dropped;
            if (marked || IsMedia(o))
            {
                foreach (var key in PayloadKeys) o.Remove(key);
            }
            return Kept(o);
        }

        private bool TryRead(Entry entry, out object? value)
        {
            if (entry.Info is null)
            {
                value = entry.Value;
                return true;
            }
            return report.TryRead(entry.Value!, entry.Info, entry.Index, out value);
        }

        private bool Marks(Entry entry) =>
            entry.Key is { } key && (MediaKeys.Contains(key) ||
                (key == "type" && TryRead(entry, out var type) && AsString(type) is { } kind && (kind == "Buffer" || MediaTypes.Contains(kind))));

        private static IEnumerable<Entry> DictionaryEntries(IDictionary dictionary)
        {
            foreach (DictionaryEntry e in dictionary) yield return new Entry(KeyText(e.Key), e.Value);
        }

        private static IEnumerable<Entry> PairEntries(IEnumerable pairs)
        {
            foreach (var pair in pairs)
            {
                var (key, value) = pair is null ? default : Pairs.GetOrAdd(pair.GetType(), t => (t.GetProperty("Key"), t.GetProperty("Value")));
                yield return key is null || value is null ? default : new Entry(KeyText(key.GetValue(pair)), value.GetValue(pair));
            }
        }

        private static IEnumerable<Entry> PropertyEntries(object owner, JsonTypeInfo info)
        {
            for (var i = 0; i < info.Properties.Count; i++)
            {
                // No getter: write-only, or [JsonIgnore].
                if (info.Properties[i].Get is not null) yield return new Entry(info.Properties[i].Name, owner, info, i);
            }
        }

        private static IEnumerable<Entry> ElementEntries(JsonElement e)
        {
            foreach (var p in e.EnumerateObject())
            {
                string? name;
                try
                {
                    name = p.Name;
                }
                catch (InvalidOperationException)
                {
                    name = null;
                }
                yield return new Entry(name, p.Value);
            }
        }

        private static IEnumerable<Entry> NodeEntries(JsonObject o)
        {
            foreach (var (key, value) in o) yield return new Entry(key, value);
        }
    }
}
