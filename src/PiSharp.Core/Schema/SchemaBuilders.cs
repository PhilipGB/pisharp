namespace PiSharp.Core.Schema;

public sealed class OptionalSchema
{
    public object? Schema { get; }
    public OptionalSchema(object? schema) { Schema = schema; }
}

/// <summary>Builders returning plain JSON Schema objects using the runtime schema value model.</summary>
public static class SchemaBuilders
{
    private static Dictionary<string, object?> Copy(IDictionary<string, object?>? options)
    {
        var result = new Dictionary<string, object?>(StringComparer.Ordinal);
        if (options is null) return result;
        foreach (var (key, value) in options) result[key] = value;
        return result;
    }

    private static Dictionary<string, object?> WithType(string type, IDictionary<string, object?>? options)
    {
        var result = new Dictionary<string, object?>(StringComparer.Ordinal) { ["type"] = type };
        if (options is not null)
            foreach (var (key, value) in options) result[key] = value;
        return result;
    }

    public static Dictionary<string, object?> Str(IDictionary<string, object?>? options = null) => WithType("string", options);
    public static Dictionary<string, object?> Num(IDictionary<string, object?>? options = null) => WithType("number", options);
    public static Dictionary<string, object?> Int(IDictionary<string, object?>? options = null) => WithType("integer", options);
    public static Dictionary<string, object?> Bigint(IDictionary<string, object?>? options = null) => WithType("bigint", options);
    public static Dictionary<string, object?> Bool(IDictionary<string, object?>? options = null) => WithType("boolean", options);
    public static Dictionary<string, object?> Nul(IDictionary<string, object?>? options = null) => WithType("null", options);
    public static Dictionary<string, object?> Bytes(IDictionary<string, object?>? options = null) => WithType("bytes", options);
    public static Dictionary<string, object?> Unknown(IDictionary<string, object?>? options = null) => Copy(options);

    public static Dictionary<string, object?> Lit(object? value, IDictionary<string, object?>? options = null)
    {
        var result = new Dictionary<string, object?>(StringComparer.Ordinal) { ["const"] = value };
        if (options is not null)
            foreach (var (key, item) in options) result[key] = item;
        return result;
    }

    public static Dictionary<string, object?> OneOf(IEnumerable<object?> values, IDictionary<string, object?>? options = null)
    {
        var result = new Dictionary<string, object?>(StringComparer.Ordinal) { ["enum"] = new List<object?>(values) };
        if (options is not null)
            foreach (var (key, item) in options) result[key] = item;
        return result;
    }

    public static Dictionary<string, object?> Union(IEnumerable<object?> schemas, IDictionary<string, object?>? options = null)
    {
        var result = new Dictionary<string, object?>(StringComparer.Ordinal) { ["anyOf"] = new List<object?>(schemas) };
        if (options is not null)
            foreach (var (key, item) in options) result[key] = item;
        return result;
    }

    public static Dictionary<string, object?> Nullable(object? schema, IDictionary<string, object?>? options = null)
    {
        var result = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["anyOf"] = new List<object?> { schema, new Dictionary<string, object?>(StringComparer.Ordinal) { ["type"] = "null" } },
        };
        if (options is not null)
            foreach (var (key, item) in options) result[key] = item;
        return result;
    }

    public static Dictionary<string, object?> Arr(object? items, IDictionary<string, object?>? options = null)
    {
        var result = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["type"] = "array",
            ["items"] = items,
        };
        if (options is not null)
            foreach (var (key, item) in options) result[key] = item;
        return result;
    }

    public static Dictionary<string, object?> Tuple(IEnumerable<object?> items, IDictionary<string, object?>? options = null)
    {
        var list = new List<object?>(items);
        var result = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["type"] = "array",
            ["prefixItems"] = list,
            ["items"] = false,
            ["minItems"] = (double)list.Count,
        };
        if (options is not null)
            foreach (var (key, item) in options) result[key] = item;
        return result;
    }

    public static Dictionary<string, object?> Map(object? value, IDictionary<string, object?>? options = null)
    {
        var result = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["type"] = "object",
            ["additionalProperties"] = value,
        };
        if (options is not null)
            foreach (var (key, item) in options) result[key] = item;
        return result;
    }

    public static Dictionary<string, object?> Unsafe(Dictionary<string, object?>? schema = null) =>
        schema ?? new Dictionary<string, object?>(StringComparer.Ordinal);

    public static Dictionary<string, object?> Recursive(string id, Func<Dictionary<string, object?>, Dictionary<string, object?>> build)
    {
        var self = new Dictionary<string, object?>(StringComparer.Ordinal) { ["$ref"] = id };
        var result = build(self);
        result["$id"] = id;
        return result;
    }

    public static OptionalSchema Opt(object? schema) => new(schema);

    public static Dictionary<string, object?> Obj(IDictionary<string, object?> properties, IDictionary<string, object?>? options = null)
    {
        var props = new Dictionary<string, object?>(StringComparer.Ordinal);
        var required = new List<object?>();
        foreach (var (name, property) in properties)
        {
            if (property is OptionalSchema optional)
            {
                props[name] = optional.Schema;
            }
            else
            {
                props[name] = property;
                required.Add(name);
            }
        }
        var open = false;
        if (options is not null && options.TryGetValue("open", out var openValue) && openValue is bool openBool)
            open = openBool;
        var result = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["type"] = "object",
            ["properties"] = props,
        };
        if (required.Count > 0) result["required"] = required;
        if (!open) result["additionalProperties"] = false;
        if (options is not null)
        {
            foreach (var (key, value) in options)
            {
                if (key == "open") continue;
                result[key] = value;
            }
        }
        return result;
    }
}
