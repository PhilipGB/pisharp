using System.Globalization;
using System.Numerics;
using System.Text.RegularExpressions;

namespace PiSharp.Core.Schema;

public sealed record ValidationError(string Path, string Keyword, string Message);

public sealed class ParseResult
{
    public bool Ok { get; init; }
    public object? Value { get; init; }
    public List<ValidationError> Errors { get; init; } = new();
}

internal sealed class Annotations
{
    public HashSet<string>? Props { get; set; }
    public bool AllProps { get; set; }
    public int Items { get; set; }
    public bool AllItems { get; set; }
    public HashSet<int>? Indexes { get; set; }
}

internal static class SchemaChecks
{
    public static bool IsBound(object? value) => value is double or BigInteger;

    public static bool IsMultiple(object? value, object? divisor)
    {
        if (value is BigInteger || divisor is BigInteger)
        {
            if (value is double vd && !SchemaValue.IsIntegerNumber(vd)) return false;
            if (divisor is double dd && !SchemaValue.IsIntegerNumber(dd)) return false;
            if (divisor is null) return false;
            BigInteger vBig = value is BigInteger vb ? vb : new BigInteger((double)value!);
            BigInteger dBig = divisor is BigInteger db ? db : new BigInteger((double)divisor!);
            return dBig != 0 && vBig % dBig == 0;
        }
        if (value is not double v || divisor is not double div) return false;
        var q = v / div;
        if (double.IsFinite(q) && Math.Floor(q) == q) return true;
        if (!double.IsFinite(q)) return v % div == 0;
        var (vc, ve) = DecimalParts(v);
        var (dc, de) = DecimalParts(div);
        if (dc == 0) return false;
        if (ve >= de)
        {
            var pow = BigInteger.Pow(10, ve - de);
            return (vc * pow) % dc == 0;
        }
        else
        {
            var pow = BigInteger.Pow(10, de - ve);
            return vc % (dc * pow) == 0;
        }
    }

    private static (BigInteger Mantissa, int Exponent) DecimalParts(double x)
    {
        var text = SchemaValue.JsNumberString(Math.Abs(x));
        string mantissa;
        int exponent;
        var e = text.IndexOfAny(['e', 'E']);
        if (e >= 0)
        {
            mantissa = text[..e];
            exponent = int.Parse(text[(e + 1)..], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture);
        }
        else
        {
            mantissa = text;
            exponent = 0;
        }
        var dot = mantissa.IndexOf('.');
        var fraction = 0;
        if (dot >= 0)
        {
            fraction = mantissa.Length - dot - 1;
            mantissa = mantissa[..dot] + mantissa[(dot + 1)..];
        }
        mantissa = mantissa.TrimStart('0');
        if (mantissa.Length == 0) return (BigInteger.Zero, 0);
        return (BigInteger.Parse(mantissa, CultureInfo.InvariantCulture), exponent - fraction);
    }

    public static int? Compare(object? a, object? b)
    {
        if (a is double da && b is double db)
        {
            if (double.IsNaN(da) || double.IsNaN(db)) return null;
            return da.CompareTo(db);
        }
        if (a is BigInteger ia && b is BigInteger ib) return ia.CompareTo(ib);
        if (a is double d && b is BigInteger ib2) return CompareDoubleBigInt(d, ib2);
        if (a is BigInteger ia2 && b is double d2)
        {
            var result = CompareDoubleBigInt(d2, ia2);
            return result is null ? null : -result.Value;
        }
        return null;
    }

    private static int? CompareDoubleBigInt(double d, BigInteger b)
    {
        if (double.IsNaN(d)) return null;
        if (double.IsPositiveInfinity(d)) return 1;
        if (double.IsNegativeInfinity(d)) return -1;
        var truncated = Math.Truncate(d);
        var truncBig = new BigInteger(truncated);
        var cmp = truncBig.CompareTo(b);
        if (cmp != 0) return cmp;
        if (d > truncated) return 1;
        if (d < truncated) return -1;
        return 0;
    }

    public static bool LessThan(object? a, object? b) => Compare(a, b) is { } c && c < 0;
    public static bool LessOrEqual(object? a, object? b) => Compare(a, b) is { } c && c <= 0;
    public static bool GreaterThan(object? a, object? b) => Compare(a, b) is { } c && c > 0;
    public static bool GreaterOrEqual(object? a, object? b) => Compare(a, b) is { } c && c >= 0;
    public static bool Equal(object? a, object? b) => Compare(a, b) is 0;

    public static int TypeBits(object? value)
    {
        switch (value)
        {
            case string: return 1;
            case double d: return SchemaValue.IsIntegerNumber(d) ? 6 : double.IsFinite(d) ? 2 : 0;
            case bool: return 8;
            case null: return 16;
            case List<object?>: return 32;
            case byte[]: return 128;
            case BigInteger: return 256;
            case Dictionary<string, object?>: return 64;
            case SchemaUndefined: return 512;
            default: return 0;
        }
    }

    public static bool TypeMatches(object? value, string type) => type switch
    {
        "string" => value is string,
        "number" => value is double d && double.IsFinite(d),
        "integer" => value is double i && double.IsFinite(i) && Math.Floor(i) == i,
        "boolean" => value is bool,
        "null" => value is null,
        "array" => value is List<object?>,
        "object" => value is Dictionary<string, object?>,
        "bytes" => value is byte[],
        "bigint" => value is BigInteger,
        "undefined" => value is SchemaUndefined,
        _ => false,
    };

    public static bool CheckTypes(List<object?> types, object? value)
    {
        if (types.Count == 1)
            return types[0] is string name && TypeMatches(value, name);
        var mask = 0;
        foreach (var type in types)
        {
            if (type is not string name) continue;
            mask |= name switch
            {
                "string" => 1,
                "number" => 2,
                "integer" => 4,
                "boolean" => 8,
                "null" => 16,
                "array" => 32,
                "object" => 64,
                "bytes" => 128,
                "bigint" => 256,
                "undefined" => 512,
                _ => 0,
            };
        }
        return (TypeBits(value) & mask) != 0;
    }

    public static bool EnumMatches(List<object?> values, object? value)
    {
        var primitives = values.Where(IsPrimitive).ToList();
        if (primitives.Count == values.Count && primitives.Count <= 8)
            return primitives.Any(p => SchemaValue.StrictEqual(p, value));
        var hasPrimitive = primitives.Any(p => PrimitiveSameValueZero(p, value));
        if (hasPrimitive) return true;
        if (value is Dictionary<string, object?> or List<object?> or byte[])
            return values.Any(v => !IsPrimitive(v) && SchemaValue.DeepEqual(v, value));
        return false;
    }

    private static bool IsPrimitive(object? value) =>
        value is not Dictionary<string, object?> && value is not List<object?> && value is not byte[];

    private static bool PrimitiveSameValueZero(object? a, object? b)
    {
        if (a is double da && b is double db && double.IsNaN(da) && double.IsNaN(db)) return true;
        return SchemaValue.StrictEqual(a, b);
    }

    public static bool ConstMatches(object? expected, object? value)
    {
        if (expected is not Dictionary<string, object?> && expected is not List<object?> && expected is not byte[])
            return SchemaValue.StrictEqual(expected, value);
        return SchemaValue.DeepEqual(value, expected);
    }

    public static bool UniqueItems(List<object?> items)
    {
        for (var i = 1; i < items.Count; i++)
            for (var j = 0; j < i; j++)
                if (SchemaValue.DeepEqual(items[i], items[j])) return false;
        return true;
    }
}

public class SchemaValidator
{
    internal object? Schema { get; }
    internal SchemaCompileOptions Options { get; }
    internal SchemaResolver Resolver { get; }
    internal string Draft { get; }
    internal IReadOnlyDictionary<string, Func<string, bool>>? Formats { get; }

    private readonly HashSet<object> _prepared = new(ReferenceEqualityComparer.Instance);

    internal static readonly HashSet<string> NeutralKeywords =
    [
        "$schema", "$comment", "title", "description", "default", "examples", "deprecated",
        "readOnly", "writeOnly", "$defs", "definitions", "contentEncoding", "contentMediaType",
        "minContains", "maxContains", "$vocabulary",
    ];

    internal static readonly HashSet<string> ObjectExtraKeywords =
    [
        "propertyNames", "minProperties", "maxProperties", "dependentRequired", "dependentSchemas", "dependencies",
    ];

    internal static readonly HashSet<string> AnnotatingKeywords =
    [
        "properties", "patternProperties", "additionalProperties", "prefixItems", "items", "additionalItems",
        "contains", "minContains", "maxContains", "allOf", "anyOf", "oneOf", "if", "then", "else", "$ref",
        "$dynamicRef", "dependentSchemas", "unevaluatedProperties", "unevaluatedItems",
    ];

    internal SchemaValidator(object? schema, SchemaCompileOptions options, SchemaResolver resolver)
    {
        Schema = schema;
        Options = options;
        Resolver = resolver;
        Draft = resolver.Draft;
        Formats = options.Formats;
    }

    internal void PrepareRoot()
    {
        PrepareNode(Schema, Resolver.RootBase);
    }

    private void PrepareNode(object? node, string baseUri)
    {
        if (node is bool) return;
        if (node is not Dictionary<string, object?> obj)
            throw new InvalidOperationException($"A schema must be an object or a boolean, got {SchemaValue.JsonStringify(node)}");
        if (_prepared.Contains(obj)) return;
        _prepared.Add(obj);
        var b = Resolver.BaseFor(obj, baseUri);
        if (Draft == "7" && SchemaValue.GetKeyword(obj, "$ref", out var refValue) && refValue is string refString)
        {
            var target = Resolver.Resolve(refString, b);
            PrepareNode(target.Node, target.Base);
            return;
        }
        var singleType = SingleType(obj);
        if (singleType != "bytes" && SchemaValue.GetKeyword(obj, "pattern", out var patternValue) && patternValue is string pattern)
            SchemaRegex.Compile(pattern);
        if (SchemaValue.GetKeyword(obj, "patternProperties", out var patternPropsValue) && patternPropsValue is Dictionary<string, object?> patternProps)
        {
            foreach (var (key, value) in patternProps)
            {
                SchemaRegex.Compile(key);
                PrepareNode(value, b);
            }
        }
        if (SchemaValue.GetKeyword(obj, "properties", out var propsValue) && propsValue is Dictionary<string, object?> props)
            foreach (var (_, value) in props) PrepareNode(value, b);
        PrepareIfKeyword(obj, "additionalProperties", b);
        PrepareIfKeyword(obj, "propertyNames", b);
        PrepareIfKeyword(obj, "contains", b);
        PrepareIfKeyword(obj, "not", b);
        if (Draft != "7")
        {
            PrepareIfKeyword(obj, "unevaluatedProperties", b);
            PrepareIfKeyword(obj, "unevaluatedItems", b);
            if (SchemaValue.GetKeyword(obj, "dependentSchemas", out var depSchemasValue) && depSchemasValue is Dictionary<string, object?> depSchemas)
                foreach (var (_, value) in depSchemas) PrepareNode(value, b);
        }
        if (SchemaValue.GetKeyword(obj, "dependencies", out var dependenciesValue) && dependenciesValue is Dictionary<string, object?> dependencies)
            foreach (var (_, value) in dependencies)
                if (value is not List<object?>) PrepareNode(value, b);
        if (SchemaValue.GetKeyword(obj, "items", out var itemsValue))
        {
            if (itemsValue is List<object?> itemList)
            {
                foreach (var item in itemList) PrepareNode(item, b);
                PrepareIfKeyword(obj, "additionalItems", b);
            }
            else
            {
                if (Draft != "7" && SchemaValue.GetKeyword(obj, "prefixItems", out var prefixItemsValue) && prefixItemsValue is List<object?> prefixItems)
                    foreach (var item in prefixItems) PrepareNode(item, b);
                PrepareNode(itemsValue, b);
            }
        }
        else if (Draft != "7" && SchemaValue.GetKeyword(obj, "prefixItems", out var onlyPrefixValue) && onlyPrefixValue is List<object?> onlyPrefix)
        {
            foreach (var item in onlyPrefix) PrepareNode(item, b);
        }
        foreach (var key in new[] { "allOf", "anyOf", "oneOf" })
        {
            if (SchemaValue.GetKeyword(obj, key, out var listValue) && listValue is List<object?> list)
                foreach (var item in list) PrepareNode(item, b);
        }
        if (SchemaValue.GetKeyword(obj, "if", out var ifValue))
        {
            var hasBranches = SchemaValue.HasKeyword(obj, "then") || SchemaValue.HasKeyword(obj, "else");
            var hasUneval = Draft != "7" && (SchemaValue.HasKeyword(obj, "unevaluatedProperties") || SchemaValue.HasKeyword(obj, "unevaluatedItems"));
            if (hasBranches || hasUneval)
            {
                PrepareNode(ifValue, b);
                PrepareIfKeyword(obj, "then", b);
                PrepareIfKeyword(obj, "else", b);
            }
        }
        if (Draft != "7")
        {
            if (SchemaValue.GetKeyword(obj, "$ref", out var schemaRef) && schemaRef is string schemaRefText)
            {
                var target = Resolver.Resolve(schemaRefText, b);
                PrepareNode(target.Node, target.Base);
            }
            if (SchemaValue.GetKeyword(obj, "$dynamicRef", out var dynamicRef) && dynamicRef is string dynamicRefText)
            {
                var target = Resolver.Resolve(dynamicRefText, b);
                PrepareNode(target.Node, target.Base);
            }
        }
    }

    private void PrepareIfKeyword(Dictionary<string, object?> obj, string keyword, string baseUri)
    {
        if (SchemaValue.GetKeyword(obj, keyword, out var value)) PrepareNode(value, baseUri);
    }

    private static string? SingleType(Dictionary<string, object?> obj)
    {
        if (!SchemaValue.GetKeyword(obj, "type", out var typeValue)) return null;
        if (typeValue is List<object?> list)
            return list.Count == 1 && list[0] is string s ? s : null;
        return typeValue is string str ? str : null;
    }

    public bool Check(object? value)
    {
        var normalized = SchemaValue.Normalize(value);
        return CheckNode(Schema, Resolver.RootBase, normalized, new List<string>());
    }

    public List<ValidationError> Errors(object? value)
    {
        var normalized = SchemaValue.Normalize(value);
        if (CheckNode(Schema, Resolver.RootBase, normalized, new List<string>())) return new List<ValidationError>();
        return new SchemaExplainer(this).Errors(normalized);
    }

    public ParseResult Validate(object? value)
    {
        var normalized = SchemaValue.Normalize(value);
        if (CheckNode(Schema, Resolver.RootBase, normalized, new List<string>()))
            return new ParseResult { Ok = true, Value = normalized };
        return new ParseResult { Ok = false, Errors = new SchemaExplainer(this).Errors(normalized) };
    }

    internal bool CheckNode(object? node, string baseUri, object? value, List<string> scope)
    {
        if (node is bool b) return b;
        if (node is not Dictionary<string, object?> obj)
            throw new InvalidOperationException($"A schema must be an object or a boolean, got {SchemaValue.JsonStringify(node)}");
        var bUri = Resolver.BaseFor(obj, baseUri);
        if (Draft == "7" && SchemaValue.GetKeyword(obj, "$ref", out var refValue) && refValue is string refText)
            return CheckRef(refText, bUri, value, scope);
        if (Draft != "7" &&
            (SchemaValue.HasKeyword(obj, "unevaluatedProperties") || SchemaValue.HasKeyword(obj, "unevaluatedItems")))
        {
            var annotations = new Annotations();
            return CheckAnnotating(node, bUri, value, annotations, scope);
        }
        var pushed = Resolver.IsResource(obj, bUri);
        if (pushed) scope.Add(bUri);
        try
        {
            return CheckPlain(obj, bUri, value, scope);
        }
        finally
        {
            if (pushed) scope.RemoveAt(scope.Count - 1);
        }
    }

    private bool CheckRef(string reference, string baseUri, object? value, List<string> scope)
    {
        var target = Resolver.Resolve(reference, baseUri);
        var pushed = target.Base != baseUri;
        if (pushed) scope.Add(target.Base);
        try
        {
            return CheckNode(target.Node, target.Base, value, scope);
        }
        finally
        {
            if (pushed) scope.RemoveAt(scope.Count - 1);
        }
    }

    private bool CheckDynamicRef(string reference, string baseUri, object? value, List<string> scope)
    {
        var initial = Resolver.Resolve(reference, baseUri);
        var uri = SchemaUri.ResolveUri(reference, baseUri);
        var doc = SchemaUri.DocumentOf(uri);
        var name = uri.Length > doc.Length ? uri[(doc.Length + 1)..] : "";
        var anchored = false;
        if (name.Length > 0 && !name.StartsWith('/') && initial.Node is Dictionary<string, object?> initialObj &&
            SchemaValue.GetKeyword(initialObj, "$dynamicAnchor", out var anchorValue) &&
            anchorValue is string anchor && anchor == name)
            anchored = true;
        if (!anchored) return CheckRef(reference, baseUri, value, scope);
        foreach (var scopeUri in scope)
        {
            if (Resolver.DynamicAnchors.TryGetValue($"{scopeUri}#{name}", out var target))
            {
                var targetBase = Resolver.BaseOf.TryGetValue(target, out var tb) ? tb : scopeUri;
                return CheckNode(target, targetBase, value, scope);
            }
        }
        return CheckNode(initial.Node, initial.Base, value, scope);
    }

    internal bool CheckPlain(Dictionary<string, object?> node, string baseUri, object? value, List<string> scope)
    {
        List<object?>? types = null;
        string? single = null;
        if (SchemaValue.GetKeyword(node, "type", out var typeValue))
        {
            types = typeValue is List<object?> typeList ? typeList : [typeValue];
            if (types.Count == 1 && types[0] is string s) single = s;
        }
        var typeInGroup = false;
        if (single == "bytes")
        {
            var min = NumberKeyword(node, "minLength") ?? 0;
            var max = NumberKeyword(node, "maxLength") ?? double.PositiveInfinity;
            if (value is not byte[] bytes || bytes.Length < min || bytes.Length > max) return false;
            typeInGroup = true;
        }
        else
        {
            if (StringGroupApplies(node))
            {
                if (!CheckStringGroup(node, single == "string", value)) return false;
                if (single == "string") typeInGroup = true;
            }
            var numericSingle = single is "number" or "integer" or "bigint";
            var mode = single == "number" ? 1 : single == "integer" ? 2 : single == "bigint" ? 3 : 0;
            if (NumberGroupApplies(node))
            {
                if (!CheckNumberGroup(node, mode, value)) return false;
                if (numericSingle) typeInGroup = true;
            }
            if (!CheckObjectGroup(node, baseUri, value, single == "object", scope, out var objectApplicable))
                return false;
            if (objectApplicable && single == "object") typeInGroup = true;
            if (!CheckArrayGroup(node, baseUri, value, single == "array", scope, out var arrayApplicable))
                return false;
            if (arrayApplicable && single == "array") typeInGroup = true;
        }
        if (types is not null && !typeInGroup && !SchemaChecks.CheckTypes(types, value)) return false;

        if (SchemaValue.GetKeyword(node, "enum", out var enumValue) && enumValue is List<object?> enumList)
            if (!SchemaChecks.EnumMatches(enumList, value)) return false;
        if (SchemaValue.HasKeyword(node, "const"))
        {
            var expected = SchemaValue.Keyword(node, "const");
            if (!SchemaChecks.ConstMatches(expected, value)) return false;
        }
        if (SchemaValue.GetKeyword(node, "allOf", out var allOfValue) && allOfValue is List<object?> allOf)
            foreach (var branch in allOf)
                if (!CheckNode(branch, baseUri, value, scope)) return false;
        if (SchemaValue.GetKeyword(node, "anyOf", out var anyOfValue) && anyOfValue is List<object?> anyOf)
        {
            var any = false;
            foreach (var branch in anyOf)
            {
                if (!CheckNode(branch, baseUri, value, scope)) continue;
                any = true;
                break;
            }
            if (!any) return false;
        }
        if (SchemaValue.GetKeyword(node, "oneOf", out var oneOfValue) && oneOfValue is List<object?> oneOf)
        {
            var count = 0;
            foreach (var branch in oneOf)
            {
                if (!CheckNode(branch, baseUri, value, scope)) continue;
                if (++count > 1) return false;
            }
            if (count != 1) return false;
        }
        if (SchemaValue.HasKeyword(node, "not") && CheckNode(SchemaValue.Keyword(node, "not"), baseUri, value, scope))
            return false;
        if (SchemaValue.HasKeyword(node, "if") &&
            (SchemaValue.HasKeyword(node, "then") || SchemaValue.HasKeyword(node, "else")))
        {
            var condition = CheckNode(SchemaValue.Keyword(node, "if"), baseUri, value, scope);
            if (condition)
            {
                if (SchemaValue.HasKeyword(node, "then") && !CheckNode(SchemaValue.Keyword(node, "then"), baseUri, value, scope))
                    return false;
            }
            else if (SchemaValue.HasKeyword(node, "else") && !CheckNode(SchemaValue.Keyword(node, "else"), baseUri, value, scope))
                return false;
        }
        if (Draft != "7")
        {
            if (SchemaValue.GetKeyword(node, "$ref", out var refValue) && refValue is string refText)
                if (!CheckRef(refText, baseUri, value, scope)) return false;
            if (SchemaValue.GetKeyword(node, "$dynamicRef", out var dynamicRef) && dynamicRef is string dynamicRefText)
                if (!CheckDynamicRef(dynamicRefText, baseUri, value, scope)) return false;
        }
        return true;
    }

    internal double? NumberKeyword(Dictionary<string, object?> node, string keyword)
    {
        if (SchemaValue.GetKeyword(node, keyword, out var value) && value is double d) return d;
        return null;
    }

    private bool StringGroupApplies(Dictionary<string, object?> node)
    {
        var min = NumberKeyword(node, "minLength");
        var max = NumberKeyword(node, "maxLength");
        var hasPattern = SchemaValue.GetKeyword(node, "pattern", out var pattern) && pattern is string;
        var hasFormat = false;
        if (Formats is not null && SchemaValue.GetKeyword(node, "format", out var formatValue) && formatValue is string formatName)
            hasFormat = Formats.ContainsKey(formatName);
        return min is not null || max is not null || hasPattern || hasFormat;
    }

    private bool CheckStringGroup(Dictionary<string, object?> node, bool strict, object? value)
    {
        var min = NumberKeyword(node, "minLength") ?? 0;
        var max = NumberKeyword(node, "maxLength") ?? double.PositiveInfinity;
        Regex? regex = null;
        if (SchemaValue.GetKeyword(node, "pattern", out var patternValue) && patternValue is string pattern)
            regex = SchemaRegex.Compile(pattern);
        Func<string, bool>? format = null;
        if (Formats is not null && SchemaValue.GetKeyword(node, "format", out var formatValue) && formatValue is string formatName &&
            Formats.TryGetValue(formatName, out var formatCheck))
            format = formatCheck;
        if (value is not string text) return !strict;
        if (!LengthOk(text, min, max)) return false;
        if (regex is not null && !regex.IsMatch(text)) return false;
        if (format is not null && !format(text)) return false;
        return true;
    }

    private static bool LengthOk(string text, double min, double max)
    {
        var units = text.Length;
        if (units < min) return false;
        if (units < 2 * min && SchemaValue.CodePoints(text) < min) return false;
        return units <= max || SchemaValue.CodePoints(text) <= max;
    }

    private bool NumberGroupApplies(Dictionary<string, object?> node)
    {
        foreach (var keyword in new[] { "minimum", "maximum", "exclusiveMinimum", "exclusiveMaximum", "multipleOf" })
            if (SchemaValue.GetKeyword(node, keyword, out var value) && SchemaChecks.IsBound(value)) return true;
        return false;
    }

    private bool CheckNumberGroup(Dictionary<string, object?> node, int mode, object? value)
    {
        var min = BoundKeyword(node, "minimum") ?? (object)double.NegativeInfinity;
        var max = BoundKeyword(node, "maximum") ?? (object)double.PositiveInfinity;
        var xmin = BoundKeyword(node, "exclusiveMinimum") ?? (object)double.NegativeInfinity;
        var xmax = BoundKeyword(node, "exclusiveMaximum") ?? (object)double.PositiveInfinity;
        var multipleOf = BoundKeyword(node, "multipleOf");
        if (value is not double && value is not BigInteger) return mode == 0;
        if (mode == 3)
        {
            if (value is not BigInteger) return false;
        }
        else if (mode != 0)
        {
            if (value is not double d || !double.IsFinite(d)) return false;
            if (mode == 2 && Math.Floor(d) != d) return false;
        }
        if (!SchemaChecks.GreaterOrEqual(value, min)) return false;
        if (!SchemaChecks.LessOrEqual(value, max)) return false;
        if (!SchemaChecks.GreaterThan(value, xmin)) return false;
        if (!SchemaChecks.LessThan(value, xmax)) return false;
        if (multipleOf is not null && !SchemaChecks.IsMultiple(value, multipleOf)) return false;
        return true;
    }

    private static object? BoundKeyword(Dictionary<string, object?> node, string keyword)
    {
        if (SchemaValue.GetKeyword(node, keyword, out var value) && SchemaChecks.IsBound(value)) return value;
        return null;
    }

    private bool CheckObjectGroup(Dictionary<string, object?> node, string baseUri, object? value, bool strict, List<string> scope, out bool applicable)
    {
        var properties = SchemaValue.GetKeyword(node, "properties", out var propsValue) && propsValue is Dictionary<string, object?> p ? p : new Dictionary<string, object?>();
        var required = new List<string>();
        if (SchemaValue.GetKeyword(node, "required", out var reqValue) && reqValue is List<object?> reqList)
            foreach (var item in reqList)
                if (item is string s) required.Add(s);
        var patternsMap = SchemaValue.GetKeyword(node, "patternProperties", out var patsValue) && patsValue is Dictionary<string, object?> pats ? pats : new Dictionary<string, object?>();
        var hasAdditional = SchemaValue.HasKeyword(node, "additionalProperties");
        var additional = SchemaValue.Keyword(node, "additionalProperties");
        var additionalIsTrue = hasAdditional && additional is bool ab && ab;
        var additionalIsFalse = hasAdditional && additional is bool af && !af;
        var additionalIsUndefined = !hasAdditional;
        var coreActive = properties.Count + required.Count + patternsMap.Count > 0 ||
            (!additionalIsUndefined && !additionalIsTrue);
        var extrasActive = false;
        foreach (var key in SchemaValidator.ObjectExtraKeywords)
            if (SchemaValue.HasKeyword(node, key)) { extrasActive = true; break; }
        applicable = coreActive || extrasActive || strict;
        if (!applicable) return true;
        if (value is not Dictionary<string, object?> obj) return !strict;
        if (coreActive)
        {
            var requiredSet = new HashSet<string>(required, StringComparer.Ordinal);
            var extraRequired = required.Where(k => !properties.ContainsKey(k)).ToList();
            object? extraCheck = null;
            if (!additionalIsUndefined && !additionalIsTrue) extraCheck = additional;
            var patternList = patternsMap.Select(kv => (Regex: SchemaRegex.Compile(kv.Key), Schema: kv.Value)).ToList();
            if (patternList.Count == 0 && extraRequired.Count == 0 && (extraCheck is null || additionalIsFalse))
            {
                var closed = additionalIsFalse;
                var requiredCount = properties.Keys.Count(requiredSet.Contains);
                var requiredSeen = 0;
                foreach (var (key, x) in obj)
                {
                    if (!properties.TryGetValue(key, out var propertySchema))
                    {
                        if (closed) return false;
                        continue;
                    }
                    var isRequired = requiredSet.Contains(key);
                    if (x is SchemaUndefined && !isRequired) continue;
                    if (!CheckNode(propertySchema, baseUri, x, scope)) return false;
                    if (isRequired) requiredSeen++;
                }
                if (requiredSeen != requiredCount) return false;
            }
            else
            {
                foreach (var (key, propertySchema) in properties)
                {
                    var hasOwn = obj.TryGetValue(key, out var x);
                    if (!hasOwn) x = SchemaUndefined.Value;
                    var isRequired = requiredSet.Contains(key);
                    if (x is SchemaUndefined)
                    {
                        if (!isRequired) continue;
                        if (!hasOwn) return false;
                    }
                    if (!CheckNode(propertySchema, baseUri, x, scope)) return false;
                }
                foreach (var key in extraRequired)
                    if (!obj.ContainsKey(key)) return false;
                var known = patternList.Count > 0 || extraCheck is not null
                    ? new HashSet<string>(properties.Keys, StringComparer.Ordinal)
                    : null;
                if (known is not null)
                {
                    foreach (var (key, item) in obj)
                    {
                        var matched = known.Contains(key);
                        foreach (var (regex, schema) in patternList)
                        {
                            if (!regex.IsMatch(key)) continue;
                            matched = true;
                            if (!CheckNode(schema, baseUri, item, scope)) return false;
                        }
                        if (!matched && extraCheck is not null && !CheckNode(extraCheck, baseUri, item, scope))
                            return false;
                    }
                }
            }
        }
        if (SchemaValue.HasKeyword(node, "propertyNames") && SchemaValue.GetKeyword(node, "propertyNames", out var namesSchema))
        {
            foreach (var key in obj.Keys)
                if (!CheckNode(namesSchema, baseUri, key, scope)) return false;
        }
        var minProps = NumberKeyword(node, "minProperties");
        var maxProps = NumberKeyword(node, "maxProperties");
        if (minProps is double minP && obj.Count < minP) return false;
        if (maxProps is double maxP && obj.Count > maxP) return false;
        var depRequired = new List<(string Key, List<object?> Values)>();
        if (Draft != "7" && SchemaValue.GetKeyword(node, "dependentRequired", out var depReqValue) && depReqValue is Dictionary<string, object?> depReq)
            foreach (var (key, listValue) in depReq)
                if (listValue is List<object?> list) depRequired.Add((key, list));
        var dependentSchemaChecks = new List<(string Key, object? Schema)>();
        if (Draft != "7" && SchemaValue.GetKeyword(node, "dependentSchemas", out var depSchemasValue) && depSchemasValue is Dictionary<string, object?> depSchemasMap)
            foreach (var (key, schema) in depSchemasMap) dependentSchemaChecks.Add((key, schema));
        if (SchemaValue.GetKeyword(node, "dependencies", out var depsValue) && depsValue is Dictionary<string, object?> deps)
        {
            foreach (var (key, dep) in deps)
            {
                if (dep is List<object?> list) depRequired.Add((key, list));
                else dependentSchemaChecks.Add((key, dep));
            }
        }
        foreach (var (key, list) in depRequired)
        {
            if (!obj.ContainsKey(key)) continue;
            foreach (var requiredKey in list)
            {
                var name = SchemaValuePropertyKey(requiredKey);
                if (!obj.ContainsKey(name)) return false;
            }
        }
        foreach (var (key, schema) in dependentSchemaChecks)
        {
            if (obj.ContainsKey(key) && !CheckNode(schema, baseUri, value, scope)) return false;
        }
        return true;
    }

    internal static string SchemaValuePropertyKey(object? value) => value switch
    {
        string s => s,
        double d => SchemaValue.JsNumberString(d),
        bool b => b ? "true" : "false",
        null => "null",
        BigInteger i => i.ToString(CultureInfo.InvariantCulture),
        _ => SchemaValue.JsonStringify(value),
    };

    private bool CheckArrayGroup(Dictionary<string, object?> node, string baseUri, object? value, bool strict, List<string> scope, out bool applicable)
    {
        List<object?> prefix;
        object? restRaw;
        var itemsPresent = SchemaValue.GetKeyword(node, "items", out var itemsValue);
        if (itemsPresent && itemsValue is List<object?> itemList)
        {
            prefix = itemList;
            restRaw = SchemaValue.Keyword(node, "additionalItems");
        }
        else
        {
            if (Draft != "7" && SchemaValue.GetKeyword(node, "prefixItems", out var prefixValue) && prefixValue is List<object?> prefixList)
                prefix = prefixList;
            else prefix = new List<object?>();
            restRaw = itemsPresent ? itemsValue : SchemaValue.Undefined;
        }
        var restIsUndefinedOrTrue = restRaw is SchemaUndefined || (restRaw is bool rb && rb);
        var hasRestCheck = !restIsUndefinedOrTrue;
        var hasPrefix = prefix.Count > 0;
        var minItems = NumberKeyword(node, "minItems");
        var maxItems = NumberKeyword(node, "maxItems");
        var hasContains = SchemaValue.HasKeyword(node, "contains");
        var unique = SchemaValue.GetKeyword(node, "uniqueItems", out var uniqueValue) && uniqueValue is bool ub && ub;
        applicable = hasPrefix || hasRestCheck || minItems is not null || maxItems is not null || hasContains || unique || strict;
        if (!applicable) return true;
        if (value is not List<object?> list) return !strict;
        if (hasPrefix || hasRestCheck)
        {
            var prefixCount = Math.Min(list.Count, prefix.Count);
            for (var i = 0; i < prefixCount; i++)
                if (!CheckNode(prefix[i], baseUri, list[i], scope)) return false;
            if (hasRestCheck)
            {
                if (restRaw is bool rf && !rf)
                {
                    if (list.Count > prefix.Count) return false;
                }
                else
                {
                    for (var i = prefix.Count; i < list.Count; i++)
                        if (!CheckNode(restRaw, baseUri, list[i], scope)) return false;
                }
            }
        }
        if (minItems is double min && list.Count < min) return false;
        if (maxItems is double max && list.Count > max) return false;
        if (hasContains)
        {
            var containsSchema = SchemaValue.Keyword(node, "contains");
            var containsMin = Draft == "7" ? 1 : (NumberKeyword(node, "minContains") ?? 1);
            var containsMax = Draft == "7" ? double.PositiveInfinity : (NumberKeyword(node, "maxContains") ?? double.PositiveInfinity);
            var count = 0;
            foreach (var item in list)
                if (CheckNode(containsSchema, baseUri, item, scope)) count++;
            if (count < containsMin || count > containsMax) return false;
        }
        if (unique && !SchemaChecks.UniqueItems(list)) return false;
        return true;
    }

    internal bool CheckAnnotating(object? node, string baseUri, object? value, Annotations annotations, List<string> scope)
    {
        if (node is bool b) return b;
        if (node is not Dictionary<string, object?> obj)
            throw new InvalidOperationException($"A schema must be an object or a boolean, got {SchemaValue.JsonStringify(node)}");
        var own = SchemaValue.HasKeyword(obj, "unevaluatedProperties") || SchemaValue.HasKeyword(obj, "unevaluatedItems");
        var target = own ? new Annotations() : annotations;
        var ok = CheckAnnotatingCore(obj, baseUri, value, target, scope);
        if (!ok) return false;
        if (own) MergeAnnotations(annotations, target);
        return true;
    }

    private bool CheckAnnotatingCore(Dictionary<string, object?> node, string baseUri, object? value, Annotations annotations, List<string> scope)
    {
        var b = Resolver.BaseFor(node, baseUri);
        var pushed = Resolver.IsResource(node, b);
        if (pushed) scope.Add(b);
        try
        {
            var rest = new Dictionary<string, object?>(StringComparer.Ordinal);
            var annotates = false;
            foreach (var (key, item) in node)
            {
                if (AnnotatingKeywords.Contains(key))
                {
                    if (!SchemaValue.IsUndefined(item)) annotates = true;
                    continue;
                }
                rest[key] = item;
            }
            if (!CheckPlain(rest, b, value, scope)) return false;
            if (!annotates) return true;
            if (SchemaValue.HasKeyword(node, "properties") || SchemaValue.HasKeyword(node, "patternProperties") ||
                SchemaValue.HasKeyword(node, "additionalProperties"))
            {
                if (!AnnotateObject(node, b, value, annotations, scope)) return false;
            }
            if (SchemaValue.HasKeyword(node, "prefixItems") || SchemaValue.HasKeyword(node, "items") ||
                SchemaValue.HasKeyword(node, "contains"))
            {
                if (!AnnotateArray(node, b, value, annotations, scope)) return false;
            }
            if (SchemaValue.GetKeyword(node, "allOf", out var allOfValue) && allOfValue is List<object?> allOf)
                foreach (var branch in allOf)
                    if (!CheckAnnotating(branch, b, value, annotations, scope)) return false;
            if (SchemaValue.GetKeyword(node, "anyOf", out var anyOfValue) && anyOfValue is List<object?> anyOf)
                if (!AnnotateUnion(anyOf, false, b, value, annotations, scope)) return false;
            if (SchemaValue.GetKeyword(node, "oneOf", out var oneOfValue) && oneOfValue is List<object?> oneOf)
                if (!AnnotateUnion(oneOf, true, b, value, annotations, scope)) return false;
            if (SchemaValue.HasKeyword(node, "if"))
            {
                var condition = SchemaValue.Keyword(node, "if");
                var local = new Annotations();
                if (CheckAnnotating(condition, b, value, local, scope))
                {
                    MergeAnnotations(annotations, local);
                    if (SchemaValue.HasKeyword(node, "then") &&
                        !CheckAnnotating(SchemaValue.Keyword(node, "then"), b, value, annotations, scope))
                        return false;
                }
                else if (SchemaValue.HasKeyword(node, "else") &&
                    !CheckAnnotating(SchemaValue.Keyword(node, "else"), b, value, annotations, scope))
                    return false;
            }
            if (Draft != "7")
            {
                if (SchemaValue.GetKeyword(node, "$ref", out var refValue) && refValue is string refText)
                {
                    var target = Resolver.Resolve(refText, b);
                    var pushedRef = target.Base != b;
                    if (pushedRef) scope.Add(target.Base);
                    try
                    {
                        if (!CheckAnnotating(target.Node, target.Base, value, annotations, scope)) return false;
                    }
                    finally
                    {
                        if (pushedRef) scope.RemoveAt(scope.Count - 1);
                    }
                }
                if (SchemaValue.GetKeyword(node, "$dynamicRef", out var dynamicRef) && dynamicRef is string dynamicRefText)
                {
                    if (!AnnotateDynamicRef(dynamicRefText, b, value, annotations, scope)) return false;
                }
            }
            if (SchemaValue.GetKeyword(node, "dependentSchemas", out var depSchemasValue) && depSchemasValue is Dictionary<string, object?> depSchemas)
            {
                foreach (var (key, schema) in depSchemas)
                {
                    if (value is not Dictionary<string, object?> obj || !obj.ContainsKey(key)) continue;
                    if (!CheckAnnotating(schema, b, value, annotations, scope)) return false;
                }
            }
            if (SchemaValue.HasKeyword(node, "unevaluatedProperties"))
            {
                if (value is Dictionary<string, object?> obj && !annotations.AllProps)
                {
                    var schema = SchemaValue.Keyword(node, "unevaluatedProperties");
                    foreach (var (key, item) in obj)
                    {
                        if (annotations.Props?.Contains(key) == true) continue;
                        if (!CheckNode(schema, b, item, scope)) return false;
                    }
                    annotations.AllProps = true;
                }
            }
            if (SchemaValue.HasKeyword(node, "unevaluatedItems"))
            {
                if (value is List<object?> list && !annotations.AllItems)
                {
                    var schema = SchemaValue.Keyword(node, "unevaluatedItems");
                    for (var i = annotations.Items; i < list.Count; i++)
                    {
                        if (annotations.Indexes?.Contains(i) == true) continue;
                        if (!CheckNode(schema, b, list[i], scope)) return false;
                    }
                    annotations.AllItems = true;
                }
            }
            return true;
        }
        finally
        {
            if (pushed) scope.RemoveAt(scope.Count - 1);
        }
    }

    private bool AnnotateObject(Dictionary<string, object?> node, string baseUri, object? value, Annotations annotations, List<string> scope)
    {
        if (value is not Dictionary<string, object?> obj) return true;
        var props = SchemaValue.GetKeyword(node, "properties", out var propsValue) && propsValue is Dictionary<string, object?> p ? p : new Dictionary<string, object?>();
        var patterns = SchemaValue.GetKeyword(node, "patternProperties", out var patsValue) && patsValue is Dictionary<string, object?> pats
            ? pats.Select(kv => (Regex: SchemaRegex.Compile(kv.Key), Schema: kv.Value)).ToList()
            : new List<(Regex Regex, object? Schema)>();
        var hasExtra = SchemaValue.HasKeyword(node, "additionalProperties");
        var extra = hasExtra ? SchemaValue.Keyword(node, "additionalProperties") : SchemaValue.Undefined;
        var seen = new List<string>();
        foreach (var (key, schema) in props)
        {
            if (!obj.TryGetValue(key, out var item)) continue;
            if (!CheckNode(schema, baseUri, item, scope)) return false;
            seen.Add(key);
        }
        foreach (var (key, item) in obj)
        {
            var matched = props.ContainsKey(key);
            foreach (var (regex, schema) in patterns)
            {
                if (!regex.IsMatch(key)) continue;
                if (!CheckNode(schema, baseUri, item, scope)) return false;
                matched = true;
                seen.Add(key);
            }
            if (!matched && hasExtra)
            {
                if (!CheckNode(extra, baseUri, item, scope)) return false;
                seen.Add(key);
            }
        }
        foreach (var key in seen)
        {
            annotations.Props ??= new HashSet<string>(StringComparer.Ordinal);
            annotations.Props.Add(key);
        }
        return true;
    }

    private bool AnnotateArray(Dictionary<string, object?> node, string baseUri, object? value, Annotations annotations, List<string> scope)
    {
        if (value is not List<object?> list) return true;
        List<object?> prefix;
        object? rest;
        var itemsPresent = SchemaValue.GetKeyword(node, "items", out var itemsValue);
        if (itemsPresent && itemsValue is List<object?> itemList)
        {
            prefix = itemList;
            rest = SchemaValue.Keyword(node, "additionalItems");
        }
        else
        {
            if (SchemaValue.GetKeyword(node, "prefixItems", out var prefixValue) && prefixValue is List<object?> prefixList)
                prefix = prefixList;
            else prefix = new List<object?>();
            rest = itemsPresent ? itemsValue : SchemaValue.Undefined;
        }
        var m = Math.Min(list.Count, prefix.Count);
        for (var i = 0; i < m; i++)
            if (!CheckNode(prefix[i], baseUri, list[i], scope)) return false;
        if (rest is not SchemaUndefined)
        {
            for (var i = prefix.Count; i < list.Count; i++)
                if (!CheckNode(rest, baseUri, list[i], scope)) return false;
            annotations.AllItems = true;
        }
        if (m > annotations.Items) annotations.Items = m;
        if (SchemaValue.HasKeyword(node, "contains"))
        {
            var contains = SchemaValue.Keyword(node, "contains");
            var min = NumberKeyword(node, "minContains") ?? 1;
            var max = NumberKeyword(node, "maxContains") ?? double.PositiveInfinity;
            var count = 0;
            for (var i = 0; i < list.Count; i++)
            {
                if (!CheckNode(contains, baseUri, list[i], scope)) continue;
                count++;
                annotations.Indexes ??= new HashSet<int>();
                annotations.Indexes.Add(i);
            }
            if (count < min || count > max) return false;
        }
        return true;
    }

    private bool AnnotateUnion(List<object?> branches, bool exactlyOne, string baseUri, object? value, Annotations annotations, List<string> scope)
    {
        var count = 0;
        foreach (var branch in branches)
        {
            var local = new Annotations();
            if (!CheckAnnotating(branch, baseUri, value, local, scope)) continue;
            count++;
            MergeAnnotations(annotations, local);
        }
        return exactlyOne ? count == 1 : count > 0;
    }

    private bool AnnotateDynamicRef(string reference, string baseUri, object? value, Annotations annotations, List<string> scope)
    {
        var initial = Resolver.Resolve(reference, baseUri);
        var uri = SchemaUri.ResolveUri(reference, baseUri);
        var doc = SchemaUri.DocumentOf(uri);
        var name = uri.Length > doc.Length ? uri[(doc.Length + 1)..] : "";
        var anchored = false;
        if (name.Length > 0 && !name.StartsWith('/') && initial.Node is Dictionary<string, object?> initialObj &&
            SchemaValue.GetKeyword(initialObj, "$dynamicAnchor", out var anchorValue) &&
            anchorValue is string anchor && anchor == name)
            anchored = true;
        if (!anchored)
        {
            var target = Resolver.Resolve(reference, baseUri);
            var pushed = target.Base != baseUri;
            if (pushed) scope.Add(target.Base);
            try
            {
                return CheckAnnotating(target.Node, target.Base, value, annotations, scope);
            }
            finally
            {
                if (pushed) scope.RemoveAt(scope.Count - 1);
            }
        }
        foreach (var scopeUri in scope)
        {
            if (Resolver.DynamicAnchors.TryGetValue($"{scopeUri}#{name}", out var target))
            {
                var targetBase = Resolver.BaseOf.TryGetValue(target, out var tb) ? tb : scopeUri;
                return CheckAnnotating(target, targetBase, value, annotations, scope);
            }
        }
        return CheckAnnotating(initial.Node, initial.Base, value, annotations, scope);
    }

    private static void MergeAnnotations(Annotations target, Annotations source)
    {
        if (source.Props is not null)
        {
            target.Props ??= new HashSet<string>(StringComparer.Ordinal);
            foreach (var key in source.Props) target.Props.Add(key);
        }
        target.AllProps |= source.AllProps;
        if (source.Items > target.Items) target.Items = source.Items;
        target.AllItems |= source.AllItems;
        if (source.Indexes is not null)
        {
            target.Indexes ??= new HashSet<int>();
            foreach (var index in source.Indexes) target.Indexes.Add(index);
        }
    }
}

public sealed class CoercingValidator : SchemaValidator
{
    internal CoercingValidator(object? schema, SchemaCompileOptions options, SchemaResolver resolver)
        : base(schema, options, resolver) { }

    public object? Coerce(object? value)
    {
        var normalized = SchemaValue.Normalize(value);
        return new SchemaCoercer(this).Coerce(normalized);
    }

    public ParseResult Parse(object? value)
    {
        var normalized = SchemaValue.Normalize(value);
        var coerced = new SchemaCoercer(this).Coerce(normalized);
        if (CheckNode(Schema, Resolver.RootBase, coerced, new List<string>()))
            return new ParseResult { Ok = true, Value = coerced };
        return new ParseResult { Ok = false, Errors = new SchemaExplainer(this).Errors(coerced) };
    }

    public object? ConvertOnly(object? value) =>
        new SchemaCoercer(this).ConvertOnly(SchemaValue.Normalize(value));
}

public static class JsonSchema
{
    public static SchemaValidator Compile(object? schema, SchemaCompileOptions? options = null)
    {
        var effective = NormalizeOptions(options);
        var normalizedSchema = SchemaValue.Normalize(schema);
        var resolver = new SchemaResolver(normalizedSchema, effective);
        SchemaValidator validator = effective.Coerce
            ? new CoercingValidator(normalizedSchema, effective, resolver)
            : new SchemaValidator(normalizedSchema, effective, resolver);
        validator.PrepareRoot();
        return validator;
    }

    public static CoercingValidator CompileCoercing(object? schema, SchemaCompileOptions? options = null)
    {
        var source = options ?? new SchemaCompileOptions();
        var effective = new SchemaCompileOptions
        {
            Draft = source.Draft,
            Formats = source.Formats,
            Schemas = source.Schemas,
            UnresolvedRefs = source.UnresolvedRefs,
            Coerce = true,
        };
        return (CoercingValidator)Compile(schema, effective);
    }

    private static SchemaCompileOptions NormalizeOptions(SchemaCompileOptions? options)
    {
        if (options is null) return new SchemaCompileOptions();
        if (options.Schemas is null) return options;
        var normalizedSchemas = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (var (key, value) in options.Schemas) normalizedSchemas[key] = SchemaValue.Normalize(value);
        return new SchemaCompileOptions
        {
            Draft = options.Draft,
            Formats = options.Formats,
            Schemas = normalizedSchemas,
            UnresolvedRefs = options.UnresolvedRefs,
            Coerce = options.Coerce,
        };
    }

    public static bool Equal(object? a, object? b) =>
        SchemaValue.DeepEqual(SchemaValue.Normalize(a), SchemaValue.Normalize(b));
}
