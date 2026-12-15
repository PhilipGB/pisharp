using System.Text.Json.Nodes;
using PiSharp.Core.Json;

namespace PiSharp.Core.Providers;

public sealed class UnsupportedStrictJsonSchemaException : Exception
{
    public UnsupportedStrictJsonSchemaException(string message) : base(message) { }
}

public sealed class GrammarConstrainedSampling
{
    public required string Format { get; init; }
    public required string Definition { get; init; }
    public required string InputProperty { get; init; }
}

public sealed class GrammarToolInputJsonBuffer
{
    public string Input { get; set; } = "";
    public bool Started { get; set; }
    public bool Closed { get; set; }
}

public static class ConstrainedSampling
{
    private static readonly string[] UnsupportedStrictKeys =
    [
        "$ref", "$defs", "definitions", "allOf", "oneOf", "patternProperties", "dependentSchemas",
        "dependencies", "unevaluatedProperties", "propertyNames", "contains", "prefixItems", "not",
        "if", "then", "else",
    ];

    private static bool IsStructuredSchema(JsonNode? schema)
    {
        if (schema is not JsonObject obj) return false;
        var types = new List<string>();
        if (obj["type"] is JsonValue tv && tv.TryGetValue<string>(out var ts)) types.Add(ts);
        else if (obj["type"] is JsonArray ta)
            foreach (var item in ta) if (item is JsonValue iv && iv.TryGetValue<string>(out var s)) types.Add(s);
        return types.Contains("object") || types.Contains("array") || obj.ContainsKey("properties") || obj.ContainsKey("items");
    }

    private static bool SchemaAllowsNull(JsonNode? schema)
    {
        if (schema is not JsonObject obj) return false;
        if (PiJson.Str(obj, "type") == "null") return true;
        if (obj["type"] is JsonArray ta && ta.Any(x => x is JsonValue v && v.TryGetValue<string>(out var s) && s == "null")) return true;
        if (obj.ContainsKey("const") && obj["const"] is null) return true;
        if (obj["enum"] is JsonArray ea && ea.Any(x => x is null)) return true;
        if (obj["anyOf"] is JsonArray aa && aa.Any(SchemaAllowsNull)) return true;
        return false;
    }

    private static void MakeNodeStrict(JsonObject schema, Func<string, JsonNode?, bool>? unsupported)
    {
        foreach (var key in UnsupportedStrictKeys)
            if (schema.ContainsKey(key))
                throw new UnsupportedStrictJsonSchemaException($"{key} schemas are unsupported");
        if (unsupported is not null)
        {
            foreach (var (key, value) in schema)
                if (unsupported(key, value))
                    throw new UnsupportedStrictJsonSchemaException($"{key}: {PiJson.Stringify(value)} is unsupported");
        }
        if (!schema.ContainsKey("type") && !schema.ContainsKey("anyOf") && !schema.ContainsKey("enum"))
            throw new UnsupportedStrictJsonSchemaException("schemas without a type are unsupported");
        if (schema.ContainsKey("anyOf"))
        {
            if (schema["anyOf"] is not JsonArray anyOf || anyOf.Count == 0)
                throw new UnsupportedStrictJsonSchemaException("anyOf must contain at least one schema");
            foreach (var variant in anyOf)
            {
                if (IsStructuredSchema(variant))
                    throw new UnsupportedStrictJsonSchemaException("object and array unions are unsupported");
                if (variant is not JsonObject vo)
                    throw new UnsupportedStrictJsonSchemaException("boolean schemas are unsupported");
                MakeNodeStrict(vo, unsupported);
            }
        }
        if (schema.ContainsKey("items"))
        {
            if (schema["items"] is JsonArray)
                throw new UnsupportedStrictJsonSchemaException("tuple schemas are unsupported");
            if (schema["items"] is not JsonObject io)
                throw new UnsupportedStrictJsonSchemaException("boolean schemas are unsupported");
            MakeNodeStrict(io, unsupported);
        }
        var isObject = PiJson.Str(schema, "type") == "object";
        if (schema.ContainsKey("properties") && !isObject)
            throw new UnsupportedStrictJsonSchemaException("properties require type object");
        if (!isObject) return;
        if (schema.ContainsKey("additionalProperties") && !(schema["additionalProperties"] is JsonValue apv && apv.TryGetValue<bool>(out var apb) && !apb))
            throw new UnsupportedStrictJsonSchemaException("schema-valued or true additionalProperties is unsupported");
        if (schema.ContainsKey("properties") && schema["properties"] is not JsonObject && schema["properties"] is not null)
            throw new UnsupportedStrictJsonSchemaException("object properties must be a schema map");
        if (schema.ContainsKey("required"))
        {
            if (schema["required"] is not JsonArray reqArr || reqArr.Any(k => k is not JsonValue kv || !kv.TryGetValue<string>(out _)))
                throw new UnsupportedStrictJsonSchemaException("object required must be a string array");
        }
        var properties = schema["properties"] as JsonObject ?? new JsonObject();
        var propertyNames = properties.Select(kv => kv.Key).ToList();
        var required = new HashSet<string>();
        if (schema["required"] is JsonArray reqList)
            foreach (var item in reqList.OfType<JsonValue>())
                if (item.TryGetValue<string>(out var rs)) required.Add(rs);
        foreach (var key in required)
            if (!propertyNames.Contains(key))
                throw new UnsupportedStrictJsonSchemaException("required contains an unknown property");
        foreach (var key in propertyNames)
        {
            var property = properties[key];
            if (property is not JsonObject po)
                throw new UnsupportedStrictJsonSchemaException("boolean schemas are unsupported");
            MakeNodeStrict(po, unsupported);
            if (!required.Contains(key) && !SchemaAllowsNull(po))
                properties[key] = new JsonObject { ["anyOf"] = new JsonArray(po.DeepClone(), new JsonObject { ["type"] = "null" }) };
        }
        schema["properties"] = properties;
        schema["required"] = new JsonArray(propertyNames.Select(n => (JsonNode?)JsonValue.Create(n)).ToArray());
        schema["additionalProperties"] = false;
    }

    public static JsonObject MakeStrictSchema(JsonNode? schema, Func<string, JsonNode?, bool>? unsupported = null)
    {
        if (schema is not JsonObject obj)
            throw new UnsupportedStrictJsonSchemaException("root schema must have type object");
        var clone = (JsonObject)obj.DeepClone();
        MakeNodeStrict(clone, unsupported);
        if (PiJson.Str(clone, "type") != "object")
            throw new UnsupportedStrictJsonSchemaException("root schema must have type object");
        return clone;
    }

    public static bool PrefersStrict(JsonObject tool)
    {
        var config = PiJson.Obj(tool, "constrainedSampling");
        return config is not null && PiJson.Str(config, "type") == "json_schema" && PiJson.Str(config, "strict") == "prefer";
    }

    public static bool? ResolveJsonSchemaStrict(JsonObject tool, bool supportsStrictMode, Func<string, JsonNode?, bool>? unsupported = null)
    {
        var config = PiJson.Obj(tool, "constrainedSampling");
        if (config is null || PiJson.Str(config, "type") != "json_schema") return null;
        var name = PiJson.Str(tool, "name") ?? "";
        if (supportsStrictMode)
        {
            try
            {
                MakeStrictSchema(tool["parameters"], unsupported);
                return true;
            }
            catch (UnsupportedStrictJsonSchemaException ex)
            {
                if (PiJson.Str(config, "strict") != "require") return null;
                throw new InvalidOperationException($"Tool \"{name}\" requires JSON-schema constrained sampling, but {ex.Message}.");
            }
        }
        if (PiJson.Str(config, "strict") == "require")
            throw new InvalidOperationException($"Tool \"{name}\" requires JSON-schema constrained sampling, but strict tools are unsupported.");
        return null;
    }

    public static JsonNode? GetJsonSchemaParameters(JsonObject tool, bool? strict) =>
        strict == true ? MakeStrictSchema(tool["parameters"]) : tool["parameters"]?.DeepClone();

    public static string GetGrammarToolInput(string toolName, JsonObject arguments, string inputProperty)
    {
        var input = arguments[inputProperty];
        if (input is JsonValue v && v.TryGetValue<string>(out var s)) return s;
        throw new InvalidOperationException($"Grammar tool call \"{toolName}\" requires argument \"{inputProperty}\" to be a string.");
    }

    private static string JsonStringContent(string value)
    {
        var quoted = PiJson.Stringify(JsonValue.Create(value));
        return quoted.Length >= 2 ? quoted[1..^1] : "";
    }

    private static string GrammarJsonStart(GrammarToolInputJsonBuffer buffer, string inputProperty)
    {
        if (buffer.Started) return "";
        buffer.Started = true;
        return $"{{\"{JsonStringContent(inputProperty)}\":\"";
    }

    public static string? AppendGrammarInputDelta(GrammarToolInputJsonBuffer buffer, string inputProperty, string inputDelta)
    {
        if (buffer.Closed)
            throw new InvalidOperationException($"grammar tool input for property \"{inputProperty}\" changed after it was closed");
        if (inputDelta.Length == 0) return null;
        buffer.Input += inputDelta;
        return GrammarJsonStart(buffer, inputProperty) + JsonStringContent(inputDelta);
    }

    public static string? CloseGrammarInputJson(GrammarToolInputJsonBuffer buffer, string inputProperty, string? finalInput)
    {
        if (buffer.Closed)
        {
            if (finalInput is null || finalInput == buffer.Input) return null;
            throw new InvalidOperationException($"grammar tool input for property \"{inputProperty}\" changed after it was closed");
        }
        if (finalInput is not null && !finalInput.StartsWith(buffer.Input, StringComparison.Ordinal))
            throw new InvalidOperationException($"grammar tool input for property \"{inputProperty}\" changed non-monotonically");
        var rest = finalInput is null ? "" : finalInput[buffer.Input.Length..];
        if (finalInput is not null) buffer.Input = finalInput;
        buffer.Closed = true;
        return $"{GrammarJsonStart(buffer, inputProperty)}{JsonStringContent(rest)}\"}}";
    }

    private static string InferGrammarInputProperty(JsonObject tool)
    {
        var schema = PiJson.Obj(tool, "parameters");
        if (schema is null || PiJson.Str(schema, "type") != "object")
            throw new InvalidOperationException("grammar constrained sampling requires an object parameter schema");
        var required = schema["required"] as JsonArray;
        if (required is null || required.Count != 1 || required[0] is not JsonValue rv || !rv.TryGetValue<string>(out var inputProperty))
            throw new InvalidOperationException("grammar constrained sampling requires exactly one required string property");
        var properties = PiJson.Obj(schema, "properties");
        var property = properties is null ? null : PiJson.Obj(properties, inputProperty);
        if (property is null)
            throw new InvalidOperationException($"grammar constrained sampling requires a properties entry for {inputProperty}");
        if (PiJson.Str(property, "type") != "string")
            throw new InvalidOperationException($"grammar constrained sampling property {inputProperty} must have type string");
        return inputProperty;
    }

    public static GrammarConstrainedSampling? ResolveGrammar(JsonObject tool, bool supportsOpenAiGrammarTools)
    {
        var config = PiJson.Obj(tool, "constrainedSampling");
        if (config is null || PiJson.Str(config, "type") != "grammar") return null;
        if (!supportsOpenAiGrammarTools) return null;
        if (!config.TryGetPropertyValue("variants", out var variantsNode) || variantsNode is null)
            throw new InvalidOperationException("Cannot read properties of undefined (reading 'openai_lark')");
        var variants = variantsNode as JsonObject;
        var lark = PiJson.Str(variants, "openai_lark");
        var regex = PiJson.Str(variants, "openai_regex");
        var hasLark = !string.IsNullOrWhiteSpace(lark);
        var hasRegex = !string.IsNullOrWhiteSpace(regex);
        var name = PiJson.Str(tool, "name") ?? "";
        if (!hasLark && !hasRegex)
            throw new InvalidOperationException($"Tool \"{name}\" cannot use grammar constrained sampling: no supported grammar variant was provided.");
        try
        {
            return new GrammarConstrainedSampling
            {
                Format = hasLark ? "lark" : "regex",
                Definition = hasLark ? lark! : regex!,
                InputProperty = InferGrammarInputProperty(tool),
            };
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException($"Tool \"{name}\" cannot use grammar constrained sampling: {ex.Message}.");
        }
    }

    public static Dictionary<string, string> GrammarInputProperties(List<JsonObject>? tools, bool supportsOpenAiGrammarTools)
    {
        var map = new Dictionary<string, string>();
        foreach (var tool in tools ?? [])
        {
            var grammar = ResolveGrammar(tool, supportsOpenAiGrammarTools);
            if (grammar is not null) map[PiJson.Str(tool, "name") ?? ""] = grammar.InputProperty;
        }
        return map;
    }

    public static JsonObject GrammarFormatObject(GrammarConstrainedSampling grammar) => new()
    {
        ["type"] = "grammar",
        ["grammar"] = new JsonObject { ["syntax"] = grammar.Format, ["definition"] = grammar.Definition },
    };
}
