using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using PiSharp.Core.Json;

namespace PiSharp.Core.Chord;

public sealed class ChordSnapshot
{
    public required JsonNode Schema { get; init; }
    public required JsonNode Normal { get; init; }
    public bool Bytes { get; init; }
}

public static class ChordSchemas
{
    private static readonly Dictionary<string, string> Keywords = BuildKeywords();
    private static readonly HashSet<string> Types = new(StringComparer.Ordinal) { "null", "boolean", "number", "integer", "string", "array", "object", "bytes" };
    private static readonly HashSet<string> BytesKeywords = new(StringComparer.Ordinal) { "type", "minLength", "maxLength" };

    private static Dictionary<string, string> BuildKeywords()
    {
        var d = new Dictionary<string, string>(StringComparer.Ordinal);
        void Add(string group, string names) { foreach (var n in names.Split(' ', StringSplitOptions.RemoveEmptyEntries)) d[n] = group; }
        Add("schema", "additionalProperties additionalItems");
        Add("schemas", "anyOf allOf prefixItems");
        Add("items", "items");
        Add("schemaMap", "properties patternProperties $defs");
        Add("type", "type");
        Add("required", "required");
        Add("enum", "enum");
        Add("data", "const default $ref $id pattern format minLength maxLength minimum maximum exclusiveMinimum exclusiveMaximum multipleOf minItems maxItems uniqueItems minProperties maxProperties readOnly writeOnly");
        Add("annotation", "title description examples $comment deprecated");
        return d;
    }

    private static int CompareCodeUnit(string a, string b) => string.CompareOrdinal(a, b);

    private static JsonNode SortedCopy(JsonNode? value)
    {
        if (value is null) return JsonValue.Create((string?)null)!;
        if (value is JsonObject obj)
        {
            var result = new JsonObject();
            foreach (var key in obj.Select(kv => kv.Key).OrderBy(k => k, StringComparer.Ordinal))
                result[key] = SortedCopy(obj[key]);
            return result;
        }
        if (value is JsonArray arr)
        {
            var result = new JsonArray();
            foreach (var item in arr) result.Add(SortedCopy(item));
            return result;
        }
        return value.DeepClone();
    }

    private static bool IsJsonValue(JsonNode? node)
    {
        if (node is null) return true;
        if (node is JsonObject obj) return obj.All(kv => IsJsonValue(kv.Value));
        if (node is JsonArray arr) return arr.All(IsJsonValue);
        if (node is JsonValue val)
        {
            if (val.TryGetValue<double>(out var d)) return double.IsFinite(d);
            return val.TryGetValue<bool>(out _) || val.TryGetValue<string>(out _) || val.TryGetValue<long>(out _) || val.TryGetValue<int>(out _);
        }
        return false;
    }

    private static List<(string Key, JsonNode? Value)> OwnEntries(JsonObject obj)
    {
        var list = obj.Select(kv => (kv.Key, kv.Value)).ToList();
        list.Sort((a, b) => CompareCodeUnit(a.Key, b.Key));
        return list;
    }

    private static (JsonNode Schema, JsonNode Normal, bool Bytes) Walk(JsonNode? source, string path, bool closedObjects, HashSet<JsonNode> ancestors)
    {
        if (source is JsonValue bv && bv.TryGetValue<bool>(out var boolSchema))
            return (JsonValue.Create(boolSchema)!, JsonValue.Create(boolSchema)!, false);
        if (source is not JsonObject obj) throw new InvalidOperationException($"{path}: expected a schema");
        if (!ancestors.Add(obj)) throw new InvalidOperationException($"{path}: cyclic schema; use $defs and $ref for recursion");
        var isBytes = PiJson.Str(obj, "type") == "bytes";
        var schema = new JsonObject();
        var normal = new JsonObject();
        var bytes = isBytes;
        foreach (var (key, value) in OwnEntries(obj))
        {
            if (!Keywords.TryGetValue(key, out var keyword) || (isBytes && keyword != "annotation" && !BytesKeywords.Contains(key)))
                throw new InvalidOperationException($"{path}: unsupported keyword \"{key}\"");
            var copy = WalkKeyword(keyword, value, $"{path}.{key}", closedObjects, ancestors);
            bytes |= copy.Bytes;
            schema[key] = copy.Schema;
            if (keyword != "annotation") normal[key] = copy.Normal;
        }
        ancestors.Remove(obj);
        if (closedObjects && IsOpenObject(schema))
            throw new InvalidOperationException($"{path}: argument objects must be closed (additionalProperties: false)");
        if (isBytes) CheckBytesBounds(schema, path);
        return (schema, normal, bytes);
    }

    private static bool IsOpenObject(JsonObject node)
    {
        var isRecord = node.ContainsKey("patternProperties") && !node.ContainsKey("properties");
        var isObject = PiJson.Str(node, "type") == "object" || node.ContainsKey("properties");
        var additional = node["additionalProperties"];
        var closed = additional is JsonValue av && av.TryGetValue<bool>(out var ab) && !ab;
        return isObject && !isRecord && !closed;
    }

    private static void CheckBytesBounds(JsonObject node, string path)
    {
        foreach (var key in new[] { "minLength", "maxLength" })
        {
            if (!node.TryGetPropertyValue(key, out var val) || val is null) continue;
            if (val is not JsonValue v || !v.TryGetValue<long>(out var n) || n < 0)
                throw new InvalidOperationException($"{path}: bytes bounds must be non-negative integers");
        }
    }

    private static (JsonNode Schema, JsonNode Normal, bool Bytes) WalkKeyword(string keyword, JsonNode? value, string path, bool closedObjects, HashSet<JsonNode> ancestors)
    {
        switch (keyword)
        {
            case "schema": return Walk(value, path, closedObjects, ancestors);
            case "schemas": return WalkList(value, path, closedObjects, ancestors);
            case "items":
                return value is JsonArray ? WalkList(value, path, closedObjects, ancestors) : Walk(value, path, closedObjects, ancestors);
            case "schemaMap":
            {
                if (value is not JsonObject map) throw new InvalidOperationException($"{path}: expected an object of schemas");
                var schemaObj = new JsonObject();
                var normalObj = new JsonObject();
                var bytes = false;
                foreach (var (key, item) in OwnEntries(map))
                {
                    var copy = Walk(item, $"{path}.{key}", closedObjects, ancestors);
                    schemaObj[key] = copy.Schema;
                    normalObj[key] = copy.Normal;
                    bytes |= copy.Bytes;
                }
                return (schemaObj, normalObj, bytes);
            }
            case "type":
            {
                if (value is not JsonValue tv || !tv.TryGetValue<string>(out var s) || !Types.Contains(s))
                {
                    var rendered = value is null ? "null" : PiJson.Stringify(value);
                    throw new InvalidOperationException($"{path}: unsupported type {rendered}");
                }
                return (JsonValue.Create(s)!, JsonValue.Create(s)!, false);
            }
            case "required":
            {
                if (value is not JsonArray arr || arr.Any(x => x is not JsonValue v || !v.TryGetValue<string>(out _)))
                    throw new InvalidOperationException($"{path}: expected an array of strings");
                var names = arr.Select(x => x!.GetValue<string>()).OrderBy(x => x, StringComparer.Ordinal).ToList();
                var a1 = new JsonArray(names.Select(x => (JsonNode?)JsonValue.Create(x)).ToArray());
                return (a1, a1.DeepClone(), false);
            }
            case "enum":
            {
                var data = Data(value, path);
                if (data.Normal is not JsonArray values) throw new InvalidOperationException($"{path}: expected an array");
                var sorted = values.Select(x => x?.DeepClone()).ToList();
                sorted.Sort((a, b) => CompareCodeUnit(PiJson.Stringify(a), PiJson.Stringify(b)));
                var arr = new JsonArray(sorted.ToArray());
                return (arr, arr.DeepClone(), false);
            }
            case "data":
            case "annotation":
                return Data(value, path);
            default: throw new InvalidOperationException($"{path}: unsupported keyword");
        }
    }

    private static (JsonNode Schema, JsonNode Normal, bool Bytes) Data(JsonNode? value, string path)
    {
        if (!IsJsonValue(value)) throw new InvalidOperationException($"{path}: expected JSON data (finite numbers, plain objects and arrays)");
        var copy = SortedCopy(value);
        return (copy, copy.DeepClone(), false);
    }

    private static (JsonNode Schema, JsonNode Normal, bool Bytes) WalkList(JsonNode? value, string path, bool closedObjects, HashSet<JsonNode> ancestors)
    {
        if (value is not JsonArray arr) throw new InvalidOperationException($"{path}: expected an array of schemas");
        var schemas = new JsonArray();
        var normals = new JsonArray();
        var bytes = false;
        for (var i = 0; i < arr.Count; i++)
        {
            var copy = Walk(arr[i], $"{path}[{i}]", closedObjects, ancestors);
            schemas.Add(copy.Schema);
            normals.Add(copy.Normal);
            bytes |= copy.Bytes;
        }
        return (schemas, normals, bytes);
    }

    public static ChordSnapshot Snapshot(JsonNode? source, string path, bool closedObjects = false) =>
        new() { Schema = Walk(source, path, closedObjects, new HashSet<JsonNode>(ReferenceEqualityComparer.Instance)).Schema,
                Normal = Walk(source, path, closedObjects, new HashSet<JsonNode>(ReferenceEqualityComparer.Instance)).Normal,
                Bytes = Walk(source, path, closedObjects, new HashSet<JsonNode>(ReferenceEqualityComparer.Instance)).Bytes };

    public static ChordSnapshot SnapshotCached(JsonNode? source, string path, bool closedObjects = false)
    {
        var r = Walk(source, path, closedObjects, new HashSet<JsonNode>(ReferenceEqualityComparer.Instance));
        return new ChordSnapshot { Schema = r.Schema, Normal = r.Normal, Bytes = r.Bytes };
    }

    public static ChordSnapshot SnapshotSchema(JsonNode? source, string path) => SnapshotCached(source, path, false);
    public static ChordSnapshot SnapshotArguments(JsonNode? source, string path) => SnapshotCached(source, path, true);
}

public static class ChordHash
{
    public static string Hash64(string text)
    {
        uint low = 0x811c9dc5u;
        uint high = 0xcbf29ce4u;
        foreach (var b in Encoding.UTF8.GetBytes(text))
        {
            low = unchecked((uint)((low ^ b) * 0x01000193u));
            high = unchecked((uint)((high ^ b) * 0x01000197u));
        }
        return high.ToString("x8", CultureInfo.InvariantCulture) + low.ToString("x8", CultureInfo.InvariantCulture);
    }

    public static string FingerprintOf(JsonNode normal)
    {
        var wrapper = new JsonObject { ["normalFormVersion"] = 2, ["value"] = normal.DeepClone() };
        return Hash64(PiJson.Stringify(wrapper));
    }

    public static string SchemaFingerprint(JsonNode schema, string name) =>
        FingerprintOf(ChordSchemas.SnapshotSchema(schema, name).Normal);
}

public sealed class ChordError : Exception
{
    public string Code { get; }
    public string? Reason { get; }
    public JsonNode? Details { get; }
    public ChordError(string code, string? reason, string message, JsonNode? details = null) : base(message)
    {
        Code = code; Reason = reason; Details = details?.DeepClone(); Data["name"] = "ChordError";
    }
    public string Name => "ChordError";
    public JsonObject ToJson()
    {
        var o = new JsonObject { ["code"] = Code };
        if (Reason is not null) o["reason"] = Reason;
        o["message"] = Message;
        if (Details is not null) o["details"] = Details.DeepClone();
        return o;
    }
    public static ChordError Invalid(string reason, string message, JsonNode? details = null) => new("invalid", reason, message, details);
    public static ChordError Forbidden(string message, JsonNode? details = null) => new("forbidden", null, message, details);
}

public sealed class ChordPluginError : Exception
{
    public string Code { get; }
    public JsonNode? Details { get; }
    public ChordPluginError(string code, string message, JsonNode? details = null) : base(message) { Code = code; Details = details?.DeepClone(); Data["name"] = "PluginError"; }
}

public sealed class ChordFailureCause
{
    public required string Kind { get; init; }
    public required ChordError Error { get; init; }
    public JsonObject ToJson()
    {
        var o = new JsonObject { ["kind"] = Kind, ["error"] = Error.ToJson() };
        return o;
    }
}

public static class ChordFailure
{
    public static ChordFailureCause OpenFailure(Exception thrown, string label)
    {
        if (thrown is ChordError ce) return new ChordFailureCause { Kind = "transient", Error = ce };
        var message = thrown.Message;
        return new ChordFailureCause { Kind = "transient", Error = new ChordError("unavailable", null, $"{label}: {message}") };
    }
}

public static class ChordNames
{
    private static readonly Regex NameRegex = new(@"^[a-z0-9@/._-]+$", RegexOptions.CultureInvariant);
    public static void CheckName(string? name, string what)
    {
        if (name is null || !NameRegex.IsMatch(name))
            throw new InvalidOperationException($"{what} {PiJson.Stringify(JsonValue.Create(name))}: expected lowercase [a-z0-9@/._-]");
    }
}

public sealed class ChordContract
{
    public required string Kind { get; init; }
    public required string Name { get; init; }
    public int Version { get; init; }
    public required string Fingerprint { get; init; }
    public required JsonArray StateOrder { get; init; }
    public required JsonArray MethodOrder { get; init; }
    public required JsonArray EventOrder { get; init; }
    public required JsonArray Ticks { get; init; }
    public required JsonObject Raw { get; init; }
}

public static class ChordDeclare
{
    private static readonly HashSet<string> Reserved = new(StringComparer.Ordinal) { "then", "release", "granted", "state", "retry" };
    private static readonly HashSet<string> ParamKeywordsString = new(StringComparer.Ordinal) { "type", "minLength", "maxLength", "pattern", "format" };
    private static readonly HashSet<string> ParamKeywordsInt = new(StringComparer.Ordinal) { "type", "minimum", "maximum", "exclusiveMinimum", "exclusiveMaximum", "multipleOf" };
    private static readonly HashSet<string> ParamKeywordsBool = new(StringComparer.Ordinal) { "type" };

    private static bool IsParamNormal(JsonNode? normal)
    {
        if (normal is not JsonObject node) return false;
        if (node["anyOf"] is JsonArray anyOf)
        {
            if (node.Count != 1) return false;
            return anyOf.All(b => b is JsonObject bo && PiJson.Str(bo, "type") == "string" && bo.TryGetPropertyValue("const", out var c) && c is JsonValue cv && cv.TryGetValue<string>(out _) && bo.Count == 2);
        }
        var type = PiJson.Str(node, "type");
        HashSet<string>? allowed = type switch { "string" => ParamKeywordsString, "integer" => ParamKeywordsInt, "boolean" => ParamKeywordsBool, _ => null };
        if (allowed is null) return false;
        return node.All(kv => allowed.Contains(kv.Key));
    }

    private static JsonNode ReadParams(JsonObject? declared, string path, out JsonArray fieldsNormal)
    {
        fieldsNormal = new JsonArray();
        if (declared is null) return new JsonArray();
        foreach (var (field, spec) in declared)
        {
            var snapshot = ChordSchemas.SnapshotSchema(spec, $"{path}.{field}");
            if (!IsParamNormal(snapshot.Normal))
                throw new InvalidOperationException($"{path}.{field}: a param is a required str(), int(), bool() or oneOf(...) of strings");
            fieldsNormal.Add(new JsonArray(JsonValue.Create(field), snapshot.Normal.DeepClone()));
        }
        return fieldsNormal;
    }

    private static JsonObject SortedDict(IEnumerable<(string Key, JsonNode Value)> entries)
    {
        var o = new JsonObject();
        foreach (var (k, v) in entries.OrderBy(e => e.Key, StringComparer.Ordinal)) o[k] = v;
        return o;
    }

    private static (JsonObject Normal, JsonObject Schema) MethodsRead(JsonObject? methods, string name, string kind)
    {
        var normal = new JsonObject();
        var order = new JsonArray();
        if (methods is null) return (normal, new JsonObject());
        foreach (var (member, raw) in methods)
        {
            var argsSpec = raw is JsonObject ro && ro.ContainsKey("args") ? ro["args"] : null;
            var resultSpec = raw is JsonObject ro2 && ro2.ContainsKey("result") ? ro2["result"] : null;
            if (raw is not JsonObject spec || !spec.ContainsKey("method"))
                throw new InvalidOperationException($"{name}.methods.{member}: expected method(...)");
            var methodObj = PiJson.Obj(spec, "method") ?? new JsonObject();
            var argsNode = methodObj["args"] ?? new JsonObject { ["type"] = "null" };
            var resultNode = methodObj["result"] ?? new JsonObject { ["type"] = "null" };
            var args = ChordSchemas.SnapshotArguments(argsNode, $"{name}.methods.{member}.args");
            var result = ChordSchemas.SnapshotSchema(resultNode, $"{name}.methods.{member}.result");
            normal[member] = new JsonObject { ["args"] = args.Normal.DeepClone(), ["result"] = result.Normal.DeepClone() };
            order.Add(member);
        }
        return (normal, new JsonObject());
    }

    private sealed class MemberEntry
    {
        public required string Name { get; init; }
        public required string Kind { get; init; }
        public JsonNode? Normal { get; init; }
        public bool Followed { get; init; }
    }

    public static ChordContract Local(string name, JsonObject declaration)
    {
        ChordNames.CheckName(name, "A contract name");
        if (declaration["version"] is not JsonValue vv || !vv.TryGetValue<long>(out var versionLong) || versionLong < 1)
            throw new InvalidOperationException($"{name}.version: expected a positive integer");
        var entries = new List<MemberEntry>();
        var stateOrder = new JsonArray();
        var methodOrder = new JsonArray();
        var eventOrder = new JsonArray();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        void Record(string member, string kind, string path)
        {
            if (!seen.Add(member)) throw new InvalidOperationException($"{path}: \"{member}\" is declared twice");
            if (Reserved.Contains(member)) throw new InvalidOperationException($"{path}: \"{member}\" is reserved: a reference has it");
        }
        if (PiJson.Obj(declaration, "members") is { } members)
        {
            foreach (var (member, value) in members)
            {
                var path = $"{name}.members.{member}";
                var obj = value as JsonObject;
                if (obj is not null && obj["method"] is not null)
                {
                    Record(member, "method", path);
                    var m = PiJson.Obj(obj, "method") ?? new JsonObject();
                    var args = ChordSchemas.SnapshotArguments(m["args"] ?? new JsonObject { ["type"] = "null" }, $"{path}.args");
                    var result = ChordSchemas.SnapshotSchema(m["result"] ?? new JsonObject { ["type"] = "null" }, $"{path}.result");
                    entries.Add(new MemberEntry { Name = member, Kind = "method", Normal = new JsonObject { ["args"] = args.Normal.DeepClone(), ["result"] = result.Normal.DeepClone() } });
                    methodOrder.Add(member);
                }
                else if (obj is not null && obj["event"] is not null)
                {
                    Record(member, "event", path);
                    var snap = ChordSchemas.SnapshotSchema(obj["event"], path);
                    if (snap.Bytes) throw new InvalidOperationException($"{path}: an event's values are JSON only (no bytes())");
                    entries.Add(new MemberEntry { Name = member, Kind = "event", Normal = new JsonObject { ["event"] = snap.Normal.DeepClone() } });
                    eventOrder.Add(member);
                }
                else if (obj is not null && obj["keyed"] is not null)
                {
                    Record(member, "keyed", path);
                    var keyed = obj["keyed"];
                    JsonNode? schemaNode = keyed is JsonObject ko && ko.ContainsKey("schema") ? ko["schema"] : keyed;
                    var snap = ChordSchemas.SnapshotSchema(schemaNode, path);
                    var node = new JsonObject { ["keyed"] = snap.Normal.DeepClone() };
                    if (keyed is JsonObject ko2 && PiJson.Str(ko2, "key") is { } keyKind) node["key"] = keyKind;
                    entries.Add(new MemberEntry { Name = member, Kind = "keyed", Normal = node });
                }
                else
                {
                    Record(member, "state", path);
                    var followed = obj is not null && obj.ContainsKey("followed");
                    var schemaNode = followed ? obj!["followed"] : value;
                    var snap = ChordSchemas.SnapshotSchema(schemaNode, path);
                    var node = new JsonObject { ["state"] = snap.Normal.DeepClone() };
                    if (followed) node["followed"] = true;
                    entries.Add(new MemberEntry { Name = member, Kind = "state", Normal = node, Followed = followed });
                    stateOrder.Add(member);
                }
            }
        }
        var paramsNormal = ReadParams(PiJson.Obj(declaration, "params"), $"{name}.params", out _);
        var membersNormal = SortedDict(entries.Select(e => (e.Name, (JsonNode)e.Normal!.DeepClone())));
        var normal = new JsonObject { ["kind"] = "local", ["params"] = paramsNormal.DeepClone(), ["members"] = membersNormal };
        var fingerprint = ChordHash.FingerprintOf(normal);
        return new ChordContract
        {
            Kind = "local", Name = name, Version = (int)versionLong, Fingerprint = fingerprint,
            StateOrder = stateOrder, MethodOrder = methodOrder, EventOrder = eventOrder,
            Ticks = new JsonArray(), Raw = (JsonObject)declaration.DeepClone(),
        };
    }

    public static ChordContract Remote(string name, JsonObject declaration)
    {
        ChordNames.CheckName(name, "A contract name");
        if (declaration["version"] is not JsonValue vv || !vv.TryGetValue<long>(out var versionLong) || versionLong < 1)
            throw new InvalidOperationException($"{name}.version: expected a positive integer");
        if (declaration["hostAddress"] is null && !declaration.ContainsKey("hostAddress"))
            throw new InvalidOperationException($"{name}.hostAddress: expected a function of the params");
        var entries = new List<MemberEntry>();
        var stateOrder = new JsonArray();
        var methodOrder = new JsonArray();
        var eventOrder = new JsonArray();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var kinds = new Dictionary<string, string>(StringComparer.Ordinal);
        void Record(string member, string kind, string path)
        {
            if (!seen.Add(member)) throw new InvalidOperationException($"{path}: \"{member}\" is declared twice");
            if (Reserved.Contains(member)) throw new InvalidOperationException($"{path}: \"{member}\" is reserved: a reference has it");
            kinds[member] = kind;
        }
        if (PiJson.Obj(declaration, "state") is { } states)
        {
            foreach (var (member, spec) in states)
            {
                var path = $"{name}.state.{member}";
                if (spec is JsonObject marker && marker["method"] is not null) throw new InvalidOperationException($"{path}: a method belongs in methods");
                if (spec is JsonObject marker2 && marker2["event"] is not null) throw new InvalidOperationException($"{path}: an event belongs in events");
                if (spec is JsonObject marker3 && marker3["keyed"] is not null) throw new InvalidOperationException($"{path}: keyed members are only in local contracts");
                Record(member, "state", path);
                var followed = spec is JsonObject fo && fo.ContainsKey("followed");
                var snap = ChordSchemas.SnapshotSchema(followed ? spec!["followed"] : spec, path);
                var node = new JsonObject { ["state"] = snap.Normal.DeepClone() };
                if (followed) node["followed"] = true;
                entries.Add(new MemberEntry { Name = member, Kind = "state", Normal = node, Followed = followed });
                stateOrder.Add(member);
            }
        }
        if (PiJson.Obj(declaration, "methods") is { } methods)
        {
            foreach (var (member, spec) in methods)
            {
                var path = $"{name}.methods.{member}";
                if (spec is not JsonObject so || so["method"] is null) throw new InvalidOperationException($"{path}: expected method(...)");
                Record(member, "method", path);
                var m = PiJson.Obj(so, "method") ?? new JsonObject();
                var args = ChordSchemas.SnapshotArguments(m["args"] ?? new JsonObject { ["type"] = "null" }, $"{path}.args");
                var result = ChordSchemas.SnapshotSchema(m["result"] ?? new JsonObject { ["type"] = "null" }, $"{path}.result");
                entries.Add(new MemberEntry { Name = member, Kind = "method", Normal = new JsonObject { ["args"] = args.Normal.DeepClone(), ["result"] = result.Normal.DeepClone() } });
                methodOrder.Add(member);
            }
        }
        if (PiJson.Obj(declaration, "events") is { } events)
        {
            foreach (var (member, spec) in events)
            {
                var path = $"{name}.events.{member}";
                Record(member, "event", path);
                var snap = ChordSchemas.SnapshotSchema(spec, path);
                if (snap.Bytes) throw new InvalidOperationException($"{path}: an event's values are JSON only (no bytes())");
                entries.Add(new MemberEntry { Name = member, Kind = "event", Normal = new JsonObject { ["event"] = snap.Normal.DeepClone() } });
                eventOrder.Add(member);
            }
        }
        // Ticks
        var declared = new Dictionary<string, (JsonNode? Label, List<string> Gives)>(StringComparer.Ordinal);
        if (PiJson.Obj(declaration, "ticks") is { } ticksObj)
        {
            foreach (var (tick, raw) in ticksObj)
            {
                var path = $"{name}.ticks.{tick}";
                if (raw is not JsonObject to) throw new InvalidOperationException($"{path}: expected a tick declaration");
                foreach (var key in to.Select(kv => kv.Key))
                    if (key is not ("label" or "gives")) throw new InvalidOperationException($"{path}: unknown key \"{key}\"");
                if (to.TryGetPropertyValue("label", out var label) && label is not null)
                {
                    if (!IsMessageData(label)) throw new InvalidOperationException($"{path}.label: expected a message ({{ namespace, key, params }})");
                }
                var gives = new List<string>();
                if (to.TryGetPropertyValue("gives", out var givesNode) && givesNode is not null)
                {
                    if (givesNode is not JsonArray ga || ga.Any(x => x is not JsonValue v || !v.TryGetValue<string>(out _)))
                        throw new InvalidOperationException($"{path}.gives: expected a list of member and tick names");
                    gives = ga.Select(x => x!.GetValue<string>()).ToList();
                    gives.Sort(StringComparer.Ordinal);
                    for (var i = 1; i < gives.Count; i++)
                        if (gives[i] == gives[i - 1]) throw new InvalidOperationException($"{path}.gives: \"{gives[i]}\" is named twice");
                }
                declared[tick] = (to["label"]?.DeepClone(), gives);
                if (Reserved.Contains(tick)) throw new InvalidOperationException($"{path}: \"{tick}\" is reserved: a reference has it");
                if (kinds.TryGetValue(tick, out var existingKind))
                    throw new InvalidOperationException($"{path}: \"{tick}\" is {(existingKind is "event" or "ordered" ? "an" : "a")} {existingKind} member; a name is a member or a tick, never both");
                kinds[tick] = "tick";
            }
        }
        foreach (var (tick, (_, gives)) in declared)
            foreach (var nameGiven in gives)
                if (!declared.ContainsKey(nameGiven) && !kinds.ContainsKey(nameGiven))
                    throw new InvalidOperationException($"{name}.ticks.{tick}.gives: \"{nameGiven}\" is no member or tick");
        // closure and cycle detection
        var closures = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        HashSet<string> ClosureOf(string tick, List<string> walking)
        {
            if (closures.TryGetValue(tick, out var known)) return known;
            var at = walking.IndexOf(tick);
            if (at != -1)
            {
                var cycle = string.Join(" → ", walking.Skip(at).Append(tick));
                throw new InvalidOperationException($"{name}.ticks.{walking[^1]}.gives: a cycle of ticks ({cycle})");
            }
            walking.Add(tick);
            var closure = new HashSet<string>(StringComparer.Ordinal) { tick };
            foreach (var gives in declared[tick].Gives)
                if (declared.ContainsKey(gives))
                    foreach (var reached in ClosureOf(gives, walking)) closure.Add(reached);
            walking.RemoveAt(walking.Count - 1);
            closures[tick] = closure;
            return closure;
        }
        foreach (var tick in declared.Keys.OrderBy(k => k, StringComparer.Ordinal)) ClosureOf(tick, new List<string>());
        var grants = new HashSet<string>(StringComparer.Ordinal);
        var ticksArray = new JsonArray();
        foreach (var tick in declared.Keys.OrderBy(k => k, StringComparer.Ordinal))
        {
            var closure = closures[tick].OrderBy(x => x, StringComparer.Ordinal).ToList();
            var given = new HashSet<string>(StringComparer.Ordinal);
            foreach (var t in closure)
                foreach (var g in declared[t].Gives)
                    if (!declared.ContainsKey(g)) given.Add(g);
            foreach (var m in given) grants.Add(m);
            var tickNode = new JsonObject { ["name"] = tick };
            var (label, gives) = declared[tick];
            if (label is not null) tickNode["label"] = label.DeepClone();
            tickNode["gives"] = new JsonArray(gives.Select(x => (JsonNode?)JsonValue.Create(x)).ToArray());
            tickNode["closure"] = new JsonArray(closure.Select(x => (JsonNode?)JsonValue.Create(x)).ToArray());
            tickNode["members"] = new JsonArray(given.OrderBy(x => x, StringComparer.Ordinal).Select(x => (JsonNode?)JsonValue.Create(x)).ToArray());
            ticksArray.Add(tickNode);
        }
        var paramsNormal = ReadParams(PiJson.Obj(declaration, "params"), $"{name}.params", out _);
        var membersNormal = SortedDict(entries.Select(e => (e.Name, (JsonNode)e.Normal!.DeepClone())));
        var ticksNormal = new JsonArray();
        foreach (var tick in declared.Keys.OrderBy(k => k, StringComparer.Ordinal))
        {
            var (_, gives) = declared[tick];
            ticksNormal.Add(new JsonObject
            {
                ["name"] = tick,
                ["gives"] = new JsonArray(gives.Select(x => (JsonNode?)JsonValue.Create(x)).ToArray()),
            });
        }
        var normal = new JsonObject
        {
            ["kind"] = "remote",
            ["params"] = paramsNormal.DeepClone(),
            ["members"] = membersNormal,
            ["ticks"] = ticksNormal,
        };
        var fingerprint = ChordHash.FingerprintOf(normal);
        return new ChordContract
        {
            Kind = "remote", Name = name, Version = (int)versionLong, Fingerprint = fingerprint,
            StateOrder = stateOrder, MethodOrder = methodOrder, EventOrder = eventOrder,
            Ticks = ticksArray, Raw = (JsonObject)declaration.DeepClone(),
        };
    }

    public static bool IsMessageData(JsonNode? value)
    {
        if (value is not JsonObject obj) return false;
        if (obj.Count != 3) return false;
        if (!obj.TryGetPropertyValue("namespace", out var ns) || ns is not JsonValue nsv || !nsv.TryGetValue<string>(out _)) return false;
        if (!obj.TryGetPropertyValue("key", out var key) || key is not JsonValue kv || !kv.TryGetValue<string>(out _)) return false;
        if (!obj.TryGetPropertyValue("params", out var pa) || pa is not JsonArray arr) return false;
        foreach (var p in arr)
        {
            if (p is null) continue;
            if (p is JsonValue jv)
            {
                if (jv.TryGetValue<string>(out _) || jv.TryGetValue<bool>(out _)) continue;
                if (jv.TryGetValue<double>(out var d) && double.IsFinite(d)) continue;
            }
            return false;
        }
        return true;
    }
}
