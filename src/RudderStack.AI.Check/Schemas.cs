using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using static RudderStack.AI.Check.Json;
using static RudderStack.AI.Check.Python;

namespace RudderStack.AI.Check;

// Implements only the draft 2020-12 keywords supported by the reference checker. Unknown keywords
// fail at load time. Messages are leaf errors, distinct and sorted, without captured values.
internal sealed class Schemas
{
    internal const string SpecFile = "ai-events-v0.4.schema.json";
    internal const string ClientFile = "ai-client-events-v0.2.schema.json";
    private const string Dialect = "https://json-schema.org/draft/2020-12/schema";
    private static readonly string[] Single = ["additionalProperties", "items", "not", "if", "then", "else"];
    private static readonly string[] Lists = ["allOf", "anyOf", "oneOf"];
    private static readonly string[] Maps = ["properties", "patternProperties", "dependentSchemas", "$defs"];
    private static readonly HashSet<string> Annotations = ["$schema", "$id", "$defs", "title", "description", "examples", "default", "$comment", "deprecated"];
    private static readonly HashSet<string> Keywords = [.. Single, .. Lists, .. Maps, "$ref", "type", "enum", "const", "required", "minLength", "maxLength", "minimum", "exclusiveMinimum", "maximum", "pattern", "uniqueItems", "minItems", "maxItems"];
    private static readonly HashSet<string> Types = ["null", "boolean", "object", "array", "number", "integer", "string"];
    private readonly Dictionary<string, Dictionary<string, object?>> _documents = [];
    private readonly Dictionary<string, Regex> _patterns = [];
    private readonly Dictionary<string, string> _paths = [];
    internal Dictionary<string, object?> Spec { get; }
    internal Dictionary<string, object?> Client { get; }
    internal Schemas(string? specPath = null, string? clientPath = null)
    {
        Spec = Load(specPath, SpecFile);
        Client = Load(clientPath, ClientFile);
        foreach (var (document, path) in new[] { (Spec, specPath ?? SpecFile), (Client, clientPath ?? ClientFile) })
        {
            var id = Text(Get(document, "$id"));
            try
            {
                var uri = new Uri(id, UriKind.Absolute);
                _documents[uri.AbsoluteUri] = document;
                _paths[id] = path;
            }
            catch (Exception e) when (e is FormatException or ArgumentException)
            { throw new CheckError($"{path}: cannot read schema"); }
        }
    }
    private Dictionary<string, object?> Load(string? path, string resource)
    {
        try
        {
            string content;
            if (path != null)
            {
                content = ReadText(path);
            }
            else
            {
                using var stream = typeof(Schemas).Assembly.GetManifestResourceStream("spec." + resource)!;
                using var reader = new StreamReader(stream, new UTF8Encoding(false, true));
                content = reader.ReadToEnd();
            }
            var parsed = Parse(content, true);
            if (parsed is not Dictionary<string, object?> m || Get(m, "$id") is not string || Get(m, "$defs") is not Dictionary<string, object?>) throw new FormatException();
            if (m.ContainsKey("$schema") && !Is(Get(m, "$schema"), Dialect) && !Is(Get(m, "$schema"), Dialect + "#")) throw new FormatException();
            CheckSchema(m, true);
            return m;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or DecoderFallbackException or FormatException or ArgumentException)
        { throw new CheckError($"{path ?? resource}: cannot read schema"); }
    }
    private void Compile(string pattern)
    {
        if (!_patterns.ContainsKey(pattern)) _patterns[pattern] = new Regex(pattern, RegexOptions.CultureInvariant);
    }
    private static bool Strings(object? v) => v is List<object?> a && a.All(x => x is string) && a.Distinct().Count() == a.Count;
    private void CheckSchema(object? schema, bool root = false)
    {
        if (schema is bool) return;
        if (schema is not Dictionary<string, object?> m) throw new FormatException();
        foreach (var (keyword, value) in m)
        {
            if ((!Keywords.Contains(keyword) && !Annotations.Contains(keyword)) || (keyword == "$id" && !root)) throw new FormatException();
            var valid = keyword switch
            {
                "$schema" or "$id" or "$ref" or "title" or "description" or "$comment" or "pattern" => value is string,
                "deprecated" or "uniqueItems" => value is bool,
                "examples" or "enum" => value is List<object?>,
                "required" => Strings(value),
                "type" => value is string t ? Types.Contains(t) : Strings(value) && ((List<object?>)value!).Count > 0 && ((List<object?>)value).All(x => Types.Contains((string)x!)),
                "minLength" or "maxLength" or "minItems" or "maxItems" => Integer(value) && Numeric(value) >= 0,
                "minimum" or "exclusiveMinimum" or "maximum" => Number(value),
                _ => true
            };
            if (!valid) throw new FormatException();
            if (Single.Contains(keyword)) CheckSchema(value);
            if (Lists.Contains(keyword))
            {
                if (value is not List<object?> a || a.Count == 0) throw new FormatException();
                foreach (var sub in a) CheckSchema(sub);
            }
            if (Maps.Contains(keyword))
            {
                if (value is not Dictionary<string, object?> map) throw new FormatException();
                foreach (var (k, sub) in map) { if (keyword == "patternProperties") Compile(k); CheckSchema(sub); }
            }
            if (keyword == "pattern") Compile((string)value!);
        }
    }
    internal List<string> Errors(Dictionary<string, object?> schema, string name, object? instance)
    {
        var found = new HashSet<string>();
        try
        {
            var defs = Obj(Get(schema, "$defs"));
            if (!defs.TryGetValue(name, out var definition)) throw new FormatException();
            Walk(instance, definition, new Uri(Text(Get(schema, "$id"))), [], found.Add);
        }
        catch (FormatException) { throw new CheckError($"{_paths[Text(Get(schema, "$id"))]}: cannot read schema"); }
        return Sorted(found);
    }
    private (object? Schema, Uri Base) Resolve(string reference, Uri basis)
    {
        if (!Uri.TryCreate(basis, reference, out var uri)) throw new FormatException();
        // Uri canonicalization repairs malformed escapes; validate the original fragment first.
        var hash = reference.IndexOf('#');
        var fragment = hash < 0 ? "" : reference[(hash + 1)..];
        for (var i = 0; i < fragment.Length; i++)
        {
            if (fragment[i] != '%') continue;
            var bytes = new List<byte>();
            while (i < fragment.Length && fragment[i] == '%')
            {
                if (i + 2 >= fragment.Length || !byte.TryParse(fragment.AsSpan(i + 1, 2), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var b)) throw new FormatException();
                bytes.Add(b);
                i += 3;
            }
            try { _ = new UTF8Encoding(false, true).GetString([.. bytes]); }
            catch (DecoderFallbackException e) { throw new FormatException("invalid UTF-8 fragment", e); }
            i--;
        }
        var pointer = Uri.UnescapeDataString(uri.Fragment.TrimStart('#'));
        var documentUri = new UriBuilder(uri) { Fragment = "" }.Uri;
        object? node = _documents.GetValueOrDefault(documentUri.AbsoluteUri);
        if (pointer.Length > 0 && !pointer.StartsWith('/')) throw new FormatException();
        foreach (var token in pointer.Split('/').Skip(1))
        {
            var key = token.Replace("~1", "/", StringComparison.Ordinal).Replace("~0", "~", StringComparison.Ordinal);
            node = node is Dictionary<string, object?> m ? Get(m, key)
                : node is List<object?> a && int.TryParse(key, out var i) && i >= 0 && i < a.Count ? a[i] : null;
        }
        if (node is not bool && node is not Dictionary<string, object?>) throw new FormatException();
        return (node, documentUri);
    }
    private static string Location(List<object> path) => "properties" + string.Concat(path.Select(p => p is int ? $"[{p}]" : $".{p}"));
    private bool Valid(object? instance, object? schema, Uri basis)
    {
        var valid = true;
        Walk(instance, schema, basis, [], _ => { valid = false; return true; });
        return valid;
    }
    private static bool IsType(object? v, string t) => t switch
    {
        "null" => v == null,
        "boolean" => v is bool,
        "object" => v is Dictionary<string, object?>,
        "array" => v is List<object?>,
        "string" => v is string,
        "number" => Number(v),
        _ => Integer(v)
    };
    private void Walk(object? instance, object? schema, Uri basis, List<object> path, Func<string, bool> emit, bool stepped = false)
    {
        if (schema is true) return;
        if (schema is false) { emit(Location(stepped ? [.. path.Take(path.Count - 1)] : path) + ": not allowed"); return; }
        var m = Obj(schema);
        void Fail(string msg) => emit(Location(path) + ": " + msg);
        foreach (var (keyword, value) in m)
        {
            var obj = instance as Dictionary<string, object?>;
            var array = instance as List<object?>;
            switch (keyword)
            {
                case "$ref":
                    var (Schema, Base) = Resolve((string)value!, basis);
                    Walk(instance, Schema, Base, path, emit);
                    break;
                case "type":
                    var types = value is List<object?> ts ? ts.Select(Text).ToList() : [Text(value)];
                    if (!types.Any(t => IsType(instance, t))) Fail("not of type " + string.Join(" or ", types));
                    break;
                case "enum": if (!((List<object?>)value!).Any(v => Equal(v, instance))) Fail("not one of " + Repr(value)); break;
                case "const": if (!Equal(value, instance)) Fail("not " + Repr(value)); break;
                case "required":
                    if (obj != null) foreach (var k in (List<object?>)value!) if (!obj.ContainsKey((string)k!)) Fail("missing required " + Repr(k));
                    break;
                case "additionalProperties":
                    if (obj != null)
                    {
                        var allowed = Obj(Get(m, "properties"));
                        var patterns = Obj(Get(m, "patternProperties")).Keys;
                        foreach (var k in obj.Keys.Where(k => !allowed.ContainsKey(k) && !patterns.Any(p => _patterns[p].IsMatch(k))))
                        {
                            if (value is Dictionary<string, object?>) Walk(obj[k], value, basis, [.. path, k], emit, true);
                            else if (value is false) Fail("unexpected " + Repr(k));
                        }
                    }
                    break;
                case "properties":
                    if (obj != null) foreach (var (k, sub) in Obj(value)) if (obj.TryGetValue(k, out var property)) Walk(property, sub, basis, [.. path, k], emit, true);
                    break;
                case "patternProperties":
                    if (obj != null) foreach (var (p, sub) in Obj(value)) foreach (var (k, v) in obj) if (_patterns[p].IsMatch(k)) Walk(v, sub, basis, [.. path, k], emit, true);
                    break;
                case "items":
                    if (array?.Count > 0)
                    {
                        if (value is false) Fail("fails items");
                        else for (var i = 0; i < array.Count; i++) Walk(array[i], value, basis, [.. path, i], emit, true);
                    }
                    break;
                case "allOf": foreach (var sub in (List<object?>)value!) Walk(instance, sub, basis, path, emit); break;
                case "anyOf": if (!((List<object?>)value!).Any(s => Valid(instance, s, basis))) Fail("matches none of anyOf"); break;
                case "oneOf": if (((List<object?>)value!).Count(s => Valid(instance, s, basis)) != 1) Fail("does not match exactly one of oneOf"); break;
                case "not": if (Valid(instance, value, basis)) Fail("matches a schema it must not"); break;
                case "if":
                    var branch = Valid(instance, value, basis) ? "then" : "else";
                    if (m.TryGetValue(branch, out var branchSchema)) Walk(instance, branchSchema, basis, path, emit);
                    break;
                case "dependentSchemas": if (obj != null) foreach (var (k, sub) in Obj(value)) if (obj.ContainsKey(k)) Walk(instance, sub, basis, path, emit); break;
                case "minLength": if (instance is string min && CodePoints(min).Count() < Numeric(value)) Fail("shorter than " + Repr(value)); break;
                case "maxLength": if (instance is string max && CodePoints(max).Count() > Numeric(value)) Fail("longer than " + Repr(value)); break;
                case "minItems": if (array?.Count < Numeric(value)) Fail("fails minItems"); break;
                case "maxItems": if (array?.Count > Numeric(value)) Fail("fails maxItems"); break;
                case "minimum": if (OrderedNumber(instance) && OrderedNumber(value) && CompareNumbers(instance, value) < 0) Fail("less than " + Repr(value)); break;
                case "exclusiveMinimum": if (OrderedNumber(instance) && OrderedNumber(value) && CompareNumbers(instance, value) <= 0) Fail("less than or equal to " + Repr(value)); break;
                case "maximum": if (OrderedNumber(instance) && OrderedNumber(value) && CompareNumbers(instance, value) > 0) Fail("greater than " + Repr(value)); break;
                case "pattern": if (instance is string s && !_patterns[(string)value!].IsMatch(s)) Fail("does not match " + Repr(value)); break;
                case "uniqueItems": if (Truthy(value) && array != null && array.Where((v, i) => array.Take(i).Any(u => Equal(u, v))).Any()) Fail("items not unique"); break;
            }
        }
    }
}
