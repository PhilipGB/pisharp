using System.Text.Json.Nodes;
using PiSharp.Core.Json;
using PiSharp.Core.Session;

namespace PiSharp.Core.Tools;

public sealed class ToolContext
{
    public string Cwd { get; init; } = Directory.GetCurrentDirectory();
    public SessionManager? Session { get; init; }
    public Models.ModelInfo? Model { get; init; }
    public string? ThinkingLevel { get; init; }
    public CancellationToken CancellationToken { get; init; }
    public PiSharp.Core.Session.AgentSession? AgentSession { get; init; }
}

public sealed class ToolResult
{
    public JsonArray Content { get; init; } = new();
    public JsonNode? Details { get; init; }
    public bool IsError { get; init; }
    public JsonNode? StructuredContent { get; init; }
    public JsonObject? Usage { get; init; }
    public bool Terminate { get; init; }
    public bool ExplicitIsError { get; init; }

    public JsonObject ToJson(bool includeStructured = true)
    {
        var o = new JsonObject { ["content"] = Content.DeepClone() };
        if (Details is not null) o["details"] = Details.DeepClone();
        if (Usage is not null) o["usage"] = Usage.DeepClone();
        if (includeStructured && StructuredContent is not null) o["structuredContent"] = StructuredContent.DeepClone();
        if (IsError) o["isError"] = true;
        if (Terminate) o["terminate"] = true;
        return o;
    }
}

public interface ITool
{
    string Name { get; }
    JsonObject Declaration { get; }
    string? PromptSnippet { get; }
    IReadOnlyList<string> PromptGuidelines { get; }
    string? Label => null;
    /// <summary>Direct, model-only, codemode, deferred, or hidden.</summary>
    string Exposure => "direct";
    bool DefaultActive => true;
    Task<ToolResult> ExecuteAsync(string toolCallId, JsonObject args, ToolContext ctx, Func<JsonObject, Task>? onUpdate, CancellationToken ct);
    Task<JsonObject> PrepareArgumentsAsync(JsonObject args, CancellationToken ct) => Task.FromResult(args);
}

public sealed class ToolException : Exception
{
    public ToolException(string message) : base(message) { }
}

/// <summary>Validates and coerces tool arguments against the tool JSON schema like pi-schema's parse().</summary>
public static class ToolSchemaValidator
{
    public static JsonObject PrepareAndValidate(ITool tool, JsonObject arguments, out string? argumentsError)
    {
        argumentsError = null;
        var schema = PiJson.Obj(tool.Declaration, "parameters") ?? new JsonObject();
        var clone = (JsonObject)arguments.DeepClone();
        clone = (JsonObject)Coerce(schema, clone)!;
        var errors = new List<(string Path, string Message)>();
        Validate(schema, clone, "", errors);
        if (errors.Count == 0) return clone;
        var errorText = string.Join("\n", errors.Select(e => $"  - {FormatPath(e.Path)}: {e.Message}"));
        var received = PiJson.Stringify(arguments, indented: true);
        throw new ToolException($"Validation failed for tool \"{tool.Name}\":\n{errorText}\n\nReceived arguments:\n{received}");
    }

    private static string FormatPath(string pointer)
    {
        if (pointer.Length == 0) return "root";
        return string.Join(".", pointer[1..].Split('/').Select(s => s.Replace("~1", "/").Replace("~0", "~")));
    }

    private static string Pointer(string path, string key) => $"{path}/{key.Replace("~", "~0").Replace("/", "~1")}";

    private static JsonNode? Coerce(JsonObject schema, JsonNode? value)
    {
        // Pass 1 + 2 combined for schemas used by tools.
        var type = PiJson.Str(schema, "type");
        if (value is null)
        {
            if (type == "string") return JsonValue.Create("null");
            if (type == "number" || type == "integer") return JsonValue.Create(0);
            if (type == "boolean") return JsonValue.Create(false);
            return null;
        }
        if (type == "string")
        {
            if (value is JsonValue v)
            {
                if (v.TryGetValue<string>(out _)) return value.DeepClone();
                if (v.TryGetValue<long>(out var l)) return JsonValue.Create(l.ToString(System.Globalization.CultureInfo.InvariantCulture));
                if (v.TryGetValue<double>(out var d)) return JsonValue.Create(d.ToString(System.Globalization.CultureInfo.InvariantCulture));
                if (v.TryGetValue<bool>(out var b)) return JsonValue.Create(b ? "true" : "false");
            }
            return value.DeepClone();
        }
        if (type is "number" or "integer")
        {
            if (value is JsonValue v)
            {
                if (v.TryGetValue<long>(out _)) return value.DeepClone();
                if (v.TryGetValue<double>(out var d))
                {
                    if (type == "integer" && !double.IsNaN(d) && !double.IsInfinity(d)) return JsonValue.Create((long)Math.Truncate(d));
                    return value.DeepClone();
                }
                if (v.TryGetValue<bool>(out var b)) return JsonValue.Create(b ? 1 : 0);
                if (v.TryGetValue<string>(out var s))
                {
                    if (string.IsNullOrEmpty(s)) return JsonValue.Create(0);
                    if (double.TryParse(s, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var parsed))
                    {
                        var num = type == "integer" ? (long)Math.Truncate(parsed) : parsed;
                        return JsonValue.Create(num);
                    }
                }
            }
            return value.DeepClone();
        }
        if (type == "boolean")
        {
            if (value is JsonValue v)
            {
                if (v.TryGetValue<bool>(out _)) return value.DeepClone();
                if (v.TryGetValue<string>(out var s))
                {
                    var lower = s.ToLowerInvariant();
                    if (lower is "true" or "1") return JsonValue.Create(true);
                    if (lower is "false" or "0") return JsonValue.Create(false);
                }
                if (v.TryGetValue<long>(out var l) && (l == 0 || l == 1)) return JsonValue.Create(l == 1);
            }
            return value.DeepClone();
        }
        if (type == "array")
        {
            JsonArray arr;
            if (value is JsonArray existing) arr = existing;
            else arr = new JsonArray(value.DeepClone());
            var items = PiJson.Obj(schema, "items");
            if (items is null) return arr;
            var result = new JsonArray();
            foreach (var item in arr) result.Add(Coerce(items, item));
            return result;
        }
        if (type == "object" || schema.ContainsKey("properties"))
        {
            if (value is not JsonObject obj) return value.DeepClone();
            var props = PiJson.Obj(schema, "properties");
            var result = new JsonObject();
            foreach (var kv in obj)
            {
                var propSchema = props is not null ? PiJson.Obj(props, kv.Key) : null;
                if (kv.Value is null && propSchema is not null)
                {
                    var required = PiJson.Arr(schema, "required")?.Any(x => x?.GetValue<string>() == kv.Key) ?? false;
                    if (!required && PiJson.Str(propSchema, "type") != "null") continue;
                }
                result[kv.Key] = propSchema is not null ? Coerce(propSchema, kv.Value) : kv.Value?.DeepClone();
            }
            return result;
        }
        return value.DeepClone();
    }

    public static void Validate(JsonObject schema, JsonNode? value, string path, List<(string Path, string Message)> errors)
    {
        if (schema["anyOf"] is JsonArray anyOf)
        {
            foreach (var branch in anyOf.OfType<JsonObject>())
            {
                var trial = new List<(string, string)>();
                Validate(branch, value, path, trial);
                if (trial.Count == 0) return;
            }
            var best = new List<(string, string)>();
            foreach (var branch in anyOf.OfType<JsonObject>())
            {
                var trial = new List<(string, string)>();
                Validate(branch, value, path, trial);
                if (best.Count == 0 || trial.Count < best.Count) best = trial;
            }
            errors.AddRange(best.Count > 0 ? best : [(path, "matches no alternative")]);
            return;
        }
        var type = PiJson.Str(schema, "type");
        if (type is not null && !MatchesType(type, value))
        {
            errors.Add((path, $"expected {type}, got {TypeName(value)}"));
            return;
        }
        if (value is JsonObject obj)
        {
            var props = PiJson.Obj(schema, "properties");
            if (PiJson.Arr(schema, "required") is { } required)
                foreach (var reqNode in required)
                {
                    var req = reqNode?.GetValue<string>();
                    if (req is null) continue;
                    if (!obj.ContainsKey(req) || obj[req] is null)
                        errors.Add((Pointer(path, req), "missing"));
                }
            if (props is not null)
            {
                foreach (var (key, propNode) in props)
                {
                    if (propNode is not JsonObject ps) continue;
                    if (obj.TryGetPropertyValue(key, out var v) && v is not null)
                        Validate(ps, v, Pointer(path, key), errors);
                }
            }
            if (schema["additionalProperties"] is JsonValue av && av.TryGetValue<bool>(out var allow) && !allow && props is not null)
            {
                foreach (var (key, _) in obj)
                    if (!props.ContainsKey(key)) errors.Add((Pointer(path, key), "unknown field"));
            }
        }
        else if (value is JsonArray arr)
        {
            var items = PiJson.Obj(schema, "items");
            if (items is not null)
                for (var i = 0; i < arr.Count; i++) Validate(items, arr[i], $"{path}/{i}", errors);
            if (schema["minItems"] is JsonValue mi && mi.TryGetValue<long>(out var min) && arr.Count < min)
                errors.Add((path, $"expected at least {min} items"));
        }
        else if (value is JsonValue sv && sv.TryGetValue<string>(out var str))
        {
            if (schema["minLength"] is JsonValue ml && ml.TryGetValue<long>(out var minLen) && str.Length < minLen)
                errors.Add((path, $"expected at least {minLen} characters"));
        }
        else if (value is JsonValue nv && type is "number" or "integer")
        {
            if (schema["minimum"] is JsonValue mv && mv.TryGetValue<double>(out var min))
            {
                var num = PiJson.ToDouble(value) ?? 0;
                if (num < min) errors.Add((path, $"expected >= {min}"));
            }
        }
    }

    private static bool MatchesType(string type, JsonNode? value) => type switch
    {
        "string" => value is JsonValue v && v.TryGetValue<string>(out _),
        "number" => value is JsonValue nv && (nv.TryGetValue<double>(out _) || nv.TryGetValue<long>(out _)),
        "integer" => value is JsonValue iv && (iv.TryGetValue<long>(out _) || (iv.TryGetValue<double>(out var d) && Math.Abs(d % 1) < double.Epsilon)),
        "boolean" => value is JsonValue bv && bv.TryGetValue<bool>(out _),
        "array" => value is JsonArray,
        "object" => value is JsonObject,
        "null" => value is null,
        _ => true,
    };

    private static string TypeName(JsonNode? value)
    {
        if (value is null) return "null";
        if (value is JsonArray) return "array";
        if (value is JsonObject) return "object";
        if (value is JsonValue v)
        {
            if (v.TryGetValue<string>(out _)) return "string";
            if (v.TryGetValue<bool>(out _)) return "boolean";
            if (v.TryGetValue<long>(out _)) return "integer";
            if (v.TryGetValue<double>(out var d)) return Math.Abs(d % 1) < double.Epsilon ? "integer" : "number";
        }
        return "unknown";
    }
}
