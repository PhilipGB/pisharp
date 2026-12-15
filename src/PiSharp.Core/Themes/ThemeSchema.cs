using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace PiSharp.Core.Themes;

/// <summary>Theme JSON schema validation matching Pi's TypeBox-compiled theme schema and error text.</summary>
public static class ThemeSchema
{
    private static readonly string[] RootProperties = ["$schema", "name", "appearance", "vars", "colors", "export"];
    private static readonly string[] RootRequired = ["name", "colors"];
    private static readonly string[] ExportProperties = ["pageBg", "cardBg", "infoBg"];
    private static readonly Regex NamePattern = new("^[^/]+$", RegexOptions.Compiled);

    private static bool IsString(JsonNode? node) => node is JsonValue v && v.TryGetValue<string>(out _);
    private static bool TryString(JsonNode? node, out string value)
    {
        if (node is JsonValue v && v.TryGetValue<string>(out var s)) { value = s; return true; }
        value = "";
        return false;
    }

    private static bool TryNumber(JsonNode? node, out double value)
    {
        if (node is JsonValue v)
        {
            if (v.TryGetValue<double>(out var d)) { value = d; return true; }
            if (v.TryGetValue<long>(out var l)) { value = l; return true; }
            if (v.TryGetValue<int>(out var i)) { value = i; return true; }
            if (v.TryGetValue<decimal>(out var m)) { value = (double)m; return true; }
        }
        value = 0;
        return false;
    }

    private static bool IsIntegerNumber(JsonNode? node, out double value)
    {
        if (!TryNumber(node, out value)) return false;
        return !double.IsNaN(value) && !double.IsInfinity(value) && value == Math.Floor(value);
    }

    private sealed class ValidationSink
    {
        private const int MaxErrors = 8;
        public SortedSet<string> MissingColors { get; } = new(StringComparer.Ordinal);
        public List<string> OtherErrors { get; } = new();
        public int ErrorCount { get; private set; }
        public bool AtCapacity => ErrorCount >= MaxErrors;

        public void Add(string path, string message)
        {
            if (AtCapacity) return;
            ErrorCount++;
            OtherErrors.Add($"  - {(path.Length == 0 ? "/" : path)}: {message}");
        }

        public void AddMissingColorTokens(IEnumerable<string> tokens)
        {
            if (AtCapacity) return;
            ErrorCount++;
            foreach (var token in tokens) MissingColors.Add(token);
        }
    }

    private static void ValidateColorValue(JsonNode? value, string path, ValidationSink sink)
    {
        // anyOf: [string, integer minimum 0 maximum 255]. TypeBox reports all failed branches, then anyOf.
        var stringOk = IsString(value);
        if (stringOk) return;

        var integerBranchErrors = new List<string>();
        if (!IsIntegerNumber(value, out var number))
        {
            integerBranchErrors.Add("must be integer");
        }
        else
        {
            if (number < 0) integerBranchErrors.Add("must be >= 0");
            if (number > 255) integerBranchErrors.Add("must be <= 255");
            if (integerBranchErrors.Count == 0) return;
        }
        sink.Add(path, "must be string");
        foreach (var e in integerBranchErrors) sink.Add(path, e);
        sink.Add(path, "must match a schema in anyOf");
    }

    private static void ValidateAppearance(JsonNode? value, string path, ValidationSink sink)
    {
        // anyOf: [const "dark", const "light"]. Each literal also has type "string".
        var branchErrors = new List<string>();
        var matched = false;
        foreach (var literal in new[] { "dark", "light" })
        {
            var errors = new List<string>();
            if (!IsString(value)) errors.Add("must be string");
            if (!(TryString(value, out var s) && s == literal)) errors.Add("must be equal to constant");
            if (errors.Count == 0) matched = true;
            branchErrors.AddRange(errors);
        }
        if (matched) return;
        foreach (var e in branchErrors) sink.Add(path, e);
        sink.Add(path, "must match a schema in anyOf");
    }

    private static void ValidateRootProperties(JsonObject obj, ValidationSink sink)
    {
        if (obj.TryGetPropertyValue("$schema", out var schemaNode))
        {
            if (!IsString(schemaNode)) sink.Add("/$schema", "must be string");
        }
        if (obj.TryGetPropertyValue("name", out var nameNode))
        {
            if (!TryString(nameNode, out var name)) sink.Add("/name", "must be string");
            else if (!NamePattern.IsMatch(name)) sink.Add("/name", "must match pattern \"^[^/]+$\"");
        }
        if (obj.TryGetPropertyValue("appearance", out var appearanceNode))
            ValidateAppearance(appearanceNode, "/appearance", sink);
        if (obj.TryGetPropertyValue("vars", out var varsNode))
        {
            if (varsNode is not JsonObject vars) sink.Add("/vars", "must be object");
            else
                foreach (var (key, value) in vars)
                    ValidateColorValue(value, $"/vars/{key}", sink);
        }
        if (obj.TryGetPropertyValue("colors", out var colorsNode))
            ValidateColors(colorsNode, sink);
        if (obj.TryGetPropertyValue("export", out var exportNode))
        {
            if (exportNode is not JsonObject export) sink.Add("/export", "must be object");
            else ValidateObject(export, "/export", ExportProperties, [], sink,
                (key, value, s) => ValidateColorValue(value, $"/export/{key}", s));
        }
    }

    private static void ValidateColors(JsonNode? node, ValidationSink sink)
    {
        if (node is not JsonObject colors)
        {
            sink.Add("/colors", "must be object");
            return;
        }
        var allowed = new HashSet<string>(ThemeTokens.Names, StringComparer.Ordinal);
        // Property keyword order in the schema: required, additionalProperties, properties.
        var missing = ThemeTokens.RequiredNames.Where(token => !colors.ContainsKey(token)).ToList();
        if (missing.Count > 0) sink.AddMissingColorTokens(missing);
        ValidateAdditionalProperties(colors, "/colors", allowed, sink);
        foreach (var descriptor in ThemeTokens.All)
        {
            if (colors.TryGetPropertyValue(descriptor.Name, out var value))
                ValidateColorValue(value, $"/colors/{descriptor.Name}", sink);
        }
    }

    private static void ValidateObject(JsonObject obj, string path, string[] propertyOrder, string[] required,
        ValidationSink sink, Action<string, JsonNode?, ValidationSink> validateProperty)
    {
        var allowed = propertyOrder.ToHashSet(StringComparer.Ordinal);
        if (required.Length > 0)
        {
            var missing = required.Where(r => !obj.ContainsKey(r)).ToList();
            if (missing.Count > 0)
                sink.Add(path, $"must have required properties {string.Join(", ", missing)}");
        }
        ValidateAdditionalProperties(obj, path, allowed, sink);
        foreach (var key in propertyOrder)
        {
            if (obj.TryGetPropertyValue(key, out var value))
                validateProperty(key, value, sink);
        }
    }

    private static void ValidateAdditionalProperties(JsonObject obj, string path, HashSet<string> allowed, ValidationSink sink)
    {
        var hasAdditional = false;
        foreach (var (key, _) in obj)
        {
            if (allowed.Contains(key)) continue;
            hasAdditional = true;
            var keyPath = path.Length == 0 ? $"/{key}" : $"{path}/{key}";
            sink.Add(keyPath, "schema is false");
        }
        if (hasAdditional)
        {
            sink.Add(path, "must not have additional properties");
        }
    }

    public static JsonNode? Validate(string label, JsonNode? json)
    {
        if (json is JsonObject named && TryString(named["name"], out var badName) && badName.Contains('/'))
        {
            throw new InvalidOperationException(
                $"Invalid theme name \"{badName}\": theme names cannot contain \"/\" because it is reserved for automatic light/dark theme settings.");
        }

        var sink = new ValidationSink();
        if (json is not JsonObject obj)
        {
            sink.Add("", "must be object");
        }
        else
        {
            // Root schema order: required, additionalProperties, properties.
            var missingRoot = RootRequired.Where(r => !obj.ContainsKey(r)).ToList();
            if (missingRoot.Count > 0)
                sink.Add("", $"must have required properties {string.Join(", ", missingRoot)}");
            ValidateAdditionalProperties(obj, "", RootProperties.ToHashSet(StringComparer.Ordinal), sink);
            ValidateRootProperties(obj, sink);
        }

        if (sink.MissingColors.Count > 0 || sink.OtherErrors.Count > 0)
        {
            var message = $"Invalid theme \"{label}\":\n";
            if (sink.MissingColors.Count > 0)
            {
                message += "\nMissing required color tokens:\n";
                message += string.Join("\n", sink.MissingColors.Select(c => $"  - {c}"));
                message += "\n\nPlease add these colors to your theme's \"colors\" object.";
                message += "\nSee the built-in themes (dark.json, light.json) for reference values.";
            }
            if (sink.OtherErrors.Count > 0)
                message += $"\n\nOther errors:\n{string.Join("\n", sink.OtherErrors)}";
            throw new InvalidOperationException(message);
        }
        return json;
    }
}
