using System.Globalization;
using System.Numerics;
using System.Text.Json.Nodes;
using PiSharp.Core.Json;
using PiSharp.Core.Schema;

static class ProbeSchema
{
    private const string Marker = "__piSchemaSpecial";

    private static object? Decode(JsonNode? node)
    {
        if (node is JsonObject obj)
        {
            if (obj.TryGetPropertyValue(Marker, out var tagNode) && tagNode is JsonValue tagValue &&
                tagValue.TryGetValue<string>(out var tag))
            {
                if (tag == "undefined") return SchemaValue.Undefined;
                if (tag == "bigint" && obj.TryGetPropertyValue("value", out var bigNode) &&
                    bigNode is JsonValue bigValue && bigValue.TryGetValue<string>(out var bigText))
                    return BigInteger.Parse(bigText, CultureInfo.InvariantCulture);
                if (tag == "bytes" && obj.TryGetPropertyValue("base64", out var bytesNode) &&
                    bytesNode is JsonValue bytesValue && bytesValue.TryGetValue<string>(out var base64))
                    return Convert.FromBase64String(base64);
                if (tag == "number" && obj.TryGetPropertyValue("value", out var numNode) &&
                    numNode is JsonValue numValue && numValue.TryGetValue<string>(out var numText))
                {
                    return numText switch
                    {
                        "NaN" => double.NaN,
                        "Infinity" => double.PositiveInfinity,
                        "-Infinity" => double.NegativeInfinity,
                        "-0" => -0.0d,
                        _ => double.Parse(numText, CultureInfo.InvariantCulture),
                    };
                }
            }
            var map = new Dictionary<string, object?>(StringComparer.Ordinal);
            foreach (var (key, value) in obj) map[key] = Decode(value);
            return map;
        }
        if (node is JsonArray arr)
        {
            var list = new List<object?>();
            foreach (var item in arr) list.Add(Decode(item));
            return list;
        }
        return SchemaValue.FromJson(node);
    }

    private static JsonNode? Encode(object? value)
    {
        switch (value)
        {
            case null:
                return null;
            case SchemaUndefined:
                return new JsonObject { [Marker] = "undefined" };
            case BigInteger big:
                return new JsonObject { [Marker] = "bigint", ["value"] = big.ToString(CultureInfo.InvariantCulture) };
            case byte[] bytes:
                return new JsonObject { [Marker] = "bytes", ["base64"] = Convert.ToBase64String(bytes) };
            case double d:
                if (double.IsNaN(d)) return new JsonObject { [Marker] = "number", ["value"] = "NaN" };
                if (double.IsPositiveInfinity(d)) return new JsonObject { [Marker] = "number", ["value"] = "Infinity" };
                if (double.IsNegativeInfinity(d)) return new JsonObject { [Marker] = "number", ["value"] = "-Infinity" };
                if (d == 0 && double.IsNegative(d)) return new JsonObject { [Marker] = "number", ["value"] = "-0" };
                return JsonValue.Create(d);
            case string s:
                return JsonValue.Create(s);
            case bool b:
                return JsonValue.Create(b);
            case List<object?> list:
            {
                var arr = new JsonArray();
                foreach (var item in list) arr.Add(Encode(item));
                return arr;
            }
            case Dictionary<string, object?> map:
            {
                var obj = new JsonObject();
                foreach (var (key, item) in map) obj[key] = Encode(item);
                return obj;
            }
            default:
                return JsonValue.Create(Convert.ToString(value, CultureInfo.InvariantCulture));
        }
    }

    private static JsonArray EncodeErrors(IEnumerable<ValidationError> errors)
    {
        var arr = new JsonArray();
        foreach (var error in errors)
            arr.Add(new JsonObject
            {
                ["path"] = error.Path,
                ["keyword"] = error.Keyword,
                ["message"] = error.Message,
            });
        return arr;
    }

    private static object? GetPath(object? root, JsonArray path)
    {
        var current = root;
        foreach (var part in path)
        {
            if (part is JsonValue v && v.TryGetValue<string>(out var key))
            {
                if (current is Dictionary<string, object?> obj && obj.TryGetValue(key, out var next)) current = next;
                else return SchemaValue.Undefined;
            }
            else if (part is JsonValue nv && nv.TryGetValue<int>(out var index))
            {
                if (current is List<object?> list && index >= 0 && index < list.Count) current = list[index];
                else return SchemaValue.Undefined;
            }
            else return SchemaValue.Undefined;
        }
        return current;
    }

    private static JsonObject EncodeParseResult(ParseResult result) => result.Ok
        ? new JsonObject { ["ok"] = true, ["value"] = Encode(result.Value) }
        : new JsonObject { ["ok"] = false, ["errors"] = EncodeErrors(result.Errors) };

    private static IReadOnlyDictionary<string, Func<string, bool>>? ReadFormats(JsonObject? options)
    {
        if (options is null || !options.TryGetPropertyValue("formats", out var formatsNode) || formatsNode is null)
            return null;
        if (formatsNode is JsonValue formatsValue && formatsValue.TryGetValue<bool>(out var all) && all)
            return SchemaFormats.All;
        if (formatsNode is JsonArray names)
        {
            var selected = new Dictionary<string, Func<string, bool>>(StringComparer.Ordinal);
            foreach (var nameNode in names)
                if (nameNode is JsonValue nameValue && nameValue.TryGetValue<string>(out var name) &&
                    SchemaFormats.All.TryGetValue(name, out var check))
                    selected[name] = check;
            return selected;
        }
        return null;
    }

    private static SchemaCompileOptions ReadOptions(JsonObject? raw, Dictionary<string, object?>? sharedSchemas)
    {
        string draft = "2020-12";
        string unresolvedRefs = "throw";
        var coerce = false;
        Dictionary<string, object?>? schemas = null;
        if (raw is not null)
        {
            if (raw.TryGetPropertyValue("draft", out var draftNode) && draftNode is JsonValue draftValue &&
                draftValue.TryGetValue<string>(out var draftText))
                draft = draftText;
            if (raw.TryGetPropertyValue("unresolvedRefs", out var unresolvedNode) && unresolvedNode is JsonValue unresolvedValue &&
                unresolvedValue.TryGetValue<string>(out var unresolvedText))
                unresolvedRefs = unresolvedText;
            if (raw.TryGetPropertyValue("coerce", out var coerceNode) && coerceNode is JsonValue coerceValue &&
                coerceValue.TryGetValue<bool>(out var coerceBool))
                coerce = coerceBool;
            if (raw.TryGetPropertyValue("schemas", out var schemasNode))
            {
                if (schemasNode is JsonValue schemasString && schemasString.TryGetValue<string>(out var sentinel) &&
                    sentinel == "$shared" && sharedSchemas is not null)
                {
                    schemas = sharedSchemas;
                }
                else if (schemasNode is JsonObject schemasObj)
                {
                    schemas = new Dictionary<string, object?>(StringComparer.Ordinal);
                    foreach (var (key, value) in schemasObj) schemas[key] = Decode(value);
                }
            }
        }
        return new SchemaCompileOptions
        {
            Draft = draft,
            Formats = ReadFormats(raw),
            Schemas = schemas,
            UnresolvedRefs = unresolvedRefs,
            Coerce = coerce,
        };
    }

    private static JsonNode BuildBuilderSuite()
    {
        var results = new JsonArray();
        void Add(string name, object? output) => results.Add(new JsonObject { ["name"] = name, ["output"] = Encode(output) });
        Add("str", SchemaBuilders.Str(new Dictionary<string, object?> { ["description"] = "File path", ["minLength"] = 1d }));
        Add("num", SchemaBuilders.Num(new Dictionary<string, object?>
        {
            ["minimum"] = 0d, ["maximum"] = 10d, ["exclusiveMinimum"] = -1d, ["exclusiveMaximum"] = 11d, ["multipleOf"] = 2d,
        }));
        Add("int", SchemaBuilders.Int(new Dictionary<string, object?> { ["minimum"] = 1d }));
        Add("bigint", SchemaBuilders.Bigint(new Dictionary<string, object?> { ["minimum"] = BigInteger.Zero }));
        Add("bool", SchemaBuilders.Bool(new Dictionary<string, object?> { ["title"] = "b" }));
        Add("nul", SchemaBuilders.Nul());
        Add("unknown", SchemaBuilders.Unknown(new Dictionary<string, object?> { ["description"] = "u" }));
        Add("lit-number", SchemaBuilders.Lit(3d));
        Add("lit-string", SchemaBuilders.Lit("text"));
        Add("oneOf", SchemaBuilders.OneOf(new object?[] { "read", "write" }));
        Add("union", SchemaBuilders.Union(new object?[] { SchemaBuilders.Str(), SchemaBuilders.Num() },
            new Dictionary<string, object?> { ["description"] = "u" }));
        Add("nullable", SchemaBuilders.Nullable(SchemaBuilders.Str()));
        Add("arr", SchemaBuilders.Arr(SchemaBuilders.Str(), new Dictionary<string, object?>
        {
            ["minItems"] = 1d, ["maxItems"] = 2d, ["uniqueItems"] = true,
        }));
        Add("tuple", SchemaBuilders.Tuple(new object?[] { SchemaBuilders.Str(), SchemaBuilders.Num() }));
        Add("map", SchemaBuilders.Map(SchemaBuilders.Num()));
        Add("unsafe-empty", SchemaBuilders.Unsafe());
        Add("unsafe-given", SchemaBuilders.Unsafe(new Dictionary<string, object?>
        {
            ["type"] = "string", ["enum"] = new List<object?> { "a", "b" },
        }));
        Add("bytes", SchemaBuilders.Bytes(new Dictionary<string, object?> { ["maxLength"] = 8d }));
        Add("str-annotations", SchemaBuilders.Str(new Dictionary<string, object?>
        {
            ["title"] = "T", ["description"] = "D", ["examples"] = new List<object?> { "a" },
            ["deprecated"] = true, ["default"] = "x",
        }));
        Add("bigint-bounds", SchemaBuilders.Bigint(new Dictionary<string, object?>
        {
            ["minimum"] = BigInteger.Zero, ["maximum"] = new BigInteger(10),
            ["exclusiveMinimum"] = new BigInteger(-1), ["exclusiveMaximum"] = new BigInteger(11),
            ["multipleOf"] = new BigInteger(5),
        }));
        Add("lit-bool", SchemaBuilders.Lit(true));
        Add("lit-null", SchemaBuilders.Lit(null));
        Add("nullable-options", SchemaBuilders.Nullable(SchemaBuilders.Str(),
            new Dictionary<string, object?> { ["description"] = "nullable" }));
        Add("obj", SchemaBuilders.Obj(new Dictionary<string, object?>
        {
            ["path"] = SchemaBuilders.Str(new Dictionary<string, object?> { ["description"] = "File path", ["minLength"] = 1d }),
            ["offset"] = SchemaBuilders.Opt(SchemaBuilders.Int(new Dictionary<string, object?> { ["minimum"] = 1d })),
            ["mode"] = SchemaBuilders.OneOf(new object?[] { "read", "write" }),
        }));
        Add("obj-open", SchemaBuilders.Obj(new Dictionary<string, object?> { ["a"] = SchemaBuilders.Str() },
            new Dictionary<string, object?> { ["open"] = true }));
        Add("recursive", SchemaBuilders.Recursive("Tree", self => SchemaBuilders.Obj(new Dictionary<string, object?>
        {
            ["name"] = SchemaBuilders.Str(),
            ["children"] = SchemaBuilders.Arr(self),
        })));
        return results;
    }

    public static JsonNode Run(JsonObject input)
    {
        var results = new JsonArray();
        var sharedSchemas = new Dictionary<string, object?>(StringComparer.Ordinal);
        if (PiJson.Obj(input, "sharedSchemas") is { } sharedObj)
            foreach (var (key, value) in sharedObj) sharedSchemas[key] = Decode(value);
        foreach (var caseNode in PiJson.Arr(input, "cases") ?? new JsonArray())
        {
            var c = caseNode as JsonObject ?? new JsonObject();
            var name = PiJson.Str(c, "name") ?? "";
            var op = PiJson.Str(c, "op") ?? "compile";
            if (op == "builders")
            {
                results.Add(new JsonObject { ["name"] = name, ["builders"] = BuildBuilderSuite() });
                continue;
            }
            if (op == "equal")
            {
                var outcomes = new JsonArray();
                foreach (var pairNode in PiJson.Arr(c, "pairs") ?? new JsonArray())
                {
                    if (pairNode is JsonArray pair && pair.Count >= 2)
                    {
                        var a = Decode(pair[0]);
                        var b = Decode(pair[1]);
                        outcomes.Add(JsonSchema.Equal(a, b));
                    }
                }
                results.Add(new JsonObject { ["name"] = name, ["results"] = outcomes });
                continue;
            }
            var schema = c.TryGetPropertyValue("schema", out var schemaNode) ? Decode(schemaNode) : null;
            var options = ReadOptions(PiJson.Obj(c, "options"), sharedSchemas);
            var checkOnly = PiJson.Bool(c, "checkOnly") == true;
            SchemaValidator? validator = null;
            string? compileError = null;
            try
            {
                validator = JsonSchema.Compile(schema, options);
            }
            catch (Exception ex)
            {
                compileError = ex.Message;
            }
            var valuesNode = PiJson.Arr(c, "values") ?? new JsonArray();
            if (checkOnly)
            {
                var checks = new JsonArray();
                if (validator is not null)
                {
                    foreach (var valueNode in valuesNode)
                    {
                        var value = Decode(valueNode);
                        var check = validator.Check(value);
                        var errors = validator.Errors(value);
                        checks.Add(new JsonObject { ["check"] = check, ["errorsEmpty"] = errors.Count == 0 });
                    }
                }
                results.Add(new JsonObject
                {
                    ["name"] = name,
                    ["compileError"] = compileError,
                    ["checks"] = checks,
                });
                continue;
            }
            var values = new JsonArray();
            if (validator is not null)
            {
                foreach (var valueNode in valuesNode)
                {
                    var value = Decode(valueNode);
                    var output = new JsonObject
                    {
                        ["check"] = validator.Check(value),
                        ["errors"] = EncodeErrors(validator.Errors(value)),
                        ["validate"] = EncodeParseResult(validator.Validate(value)),
                    };
                    if (options.Coerce)
                    {
                        var coercing = (CoercingValidator)validator;
                        var coerced = coercing.Coerce(value);
                        output["coerce"] = Encode(coerced);
                        output["coerceSame"] = SchemaValue.StrictEqual(coerced, value);
                        var samePaths = new JsonArray();
                        if (PiJson.Arr(c, "identityPaths") is { } identityPaths)
                        {
                            foreach (var pathNode in identityPaths)
                            {
                                if (pathNode is not JsonArray path) continue;
                                var before = GetPath(value, path);
                                var after = GetPath(coerced, path);
                                samePaths.Add(SchemaValue.StrictEqual(before, after));
                            }
                        }
                        output["coerceSamePaths"] = samePaths;
                        output["originalAfter"] = Encode(value);
                        output["parse"] = EncodeParseResult(coercing.Parse(value));
                    }
                    values.Add(output);
                }
            }
            results.Add(new JsonObject
            {
                ["name"] = name,
                ["compileError"] = compileError,
                ["values"] = values,
            });
        }
        return new JsonObject { ["cases"] = results };
    }
}
