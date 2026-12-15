using System.Globalization;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;

namespace PiSharp.Core.Schema;

internal readonly record struct Converted(bool Has, object? Value)
{
    public static Converted None => new(false, null);
    public static Converted Some(object? value) => new(true, value);
}

internal readonly struct JsKey
{
    public object? Value { get; }
    public JsKey(object? value) { Value = value; }
}

internal sealed class JsKeyComparer : IEqualityComparer<JsKey>
{
    public static readonly JsKeyComparer Instance = new();

    public bool Equals(JsKey x, JsKey y) => JsObjectIs.Equal(x.Value, y.Value);

    public int GetHashCode(JsKey obj)
    {
        var value = obj.Value;
        if (value is null) return 0;
        if (value is double d)
        {
            if (double.IsNaN(d)) return 0x7ff80000;
            if (d == 0) return 0;
            return d.GetHashCode();
        }
        if (value is string s) return StringComparer.Ordinal.GetHashCode(s);
        if (value is bool b) return b ? 1 : 0;
        if (value is BigInteger bi) return bi.GetHashCode();
        return RuntimeHelpers.GetHashCode(value);
    }
}

internal static class JsObjectIs
{
    public static bool Equal(object? a, object? b)
    {
        if (a is null && b is null) return true;
        if (a is null || b is null) return false;
        if (a is double da && b is double db)
        {
            if (double.IsNaN(da) && double.IsNaN(db)) return true;
            if (double.IsNaN(da) || double.IsNaN(db)) return false;
            if (da == 0 && db == 0) return BitConverter.DoubleToInt64Bits(da) == BitConverter.DoubleToInt64Bits(db);
            return da == db;
        }
        if (a is string sa && b is string sb) return string.Equals(sa, sb, StringComparison.Ordinal);
        if (a is bool ba && b is bool bb) return ba == bb;
        if (a is BigInteger ia && b is BigInteger ib) return ia == ib;
        return ReferenceEquals(a, b);
    }
}

internal sealed class SchemaCoercer
{
    private readonly SchemaValidator _validator;
    private readonly object? _schema;
    private readonly List<object?> _entered = new();
    private int _cuts;
    private Dictionary<object, Dictionary<JsKey, object?>>? _memo;

    private const long MaxSafeInteger = 9007199254740991L;
    private const long MinSafeInteger = -9007199254740991L;

    private static readonly Regex BigIntSuffix = new(@"^-?(0|[1-9][0-9]*)n\z", RegexOptions.CultureInvariant);
    private static readonly Regex BigIntDecimal = new(@"^-?(0|[1-9][0-9]*)\.[0-9]+\z", RegexOptions.CultureInvariant);
    private static readonly Regex BigIntInteger = new(@"^-?(0|[1-9][0-9]*)\z", RegexOptions.CultureInvariant);
    private static readonly Regex DecimalNumber = new(@"^[+-]?(?:[0-9]+\.?[0-9]*|\.[0-9]+)(?:[eE][+-]?[0-9]+)?\z", RegexOptions.CultureInvariant);
    private static readonly Regex HexNumber = new(@"^0[xX][0-9a-fA-F]+\z", RegexOptions.CultureInvariant);
    private static readonly Regex BinaryNumber = new(@"^0[bB][01]+\z", RegexOptions.CultureInvariant);
    private static readonly Regex OctalNumber = new(@"^0[oO][0-7]+\z", RegexOptions.CultureInvariant);

    public SchemaCoercer(SchemaValidator validator)
    {
        _validator = validator;
        _schema = validator.Schema;
    }

    public object? Coerce(object? value)
    {
        var rootBase = _validator.Resolver.RootBase;
        var withoutNulls = DropOptionalNulls(value, _schema, rootBase);
        return CoerceTypes(ConvertOnly(withoutNulls), _schema, rootBase);
    }

    public object? ConvertOnly(object? value)
    {
        try
        {
            return Convert(_schema, _validator.Resolver.RootBase, value);
        }
        finally
        {
            _memo = null;
            _cuts = 0;
        }
    }

    private object? Reenter(Dictionary<string, object?> node, string baseUri, object? value, bool memoize)
    {
        for (var i = 0; i < _entered.Count; i += 2)
        {
            if (ReferenceEquals(_entered[i], node) && JsObjectIs.Equal(_entered[i + 1], value))
            {
                _cuts++;
                return value;
            }
        }
        if (memoize && _memo is not null && _memo.TryGetValue(node, out var values) &&
            values.TryGetValue(new JsKey(value), out var memoized))
            return memoized;
        var cutsBefore = _cuts;
        _entered.Add(node);
        _entered.Add(value);
        object? result;
        try
        {
            result = Convert(node, baseUri, value);
        }
        finally
        {
            _entered.RemoveRange(_entered.Count - 2, 2);
        }
        if (memoize && _cuts == cutsBefore)
        {
            _memo ??= new Dictionary<object, Dictionary<JsKey, object?>>(ReferenceEqualityComparer.Instance);
            if (!_memo.TryGetValue(node, out values))
            {
                values = new Dictionary<JsKey, object?>(JsKeyComparer.Instance);
                _memo[node] = values;
            }
            values[new JsKey(value)] = result;
        }
        return result;
    }

    private bool? Passes(object? node, string baseUri, object? value)
    {
        try
        {
            return _validator.CheckNode(node, BaseOf(node, baseUri), value, new List<string>());
        }
        catch
        {
            return null;
        }
    }

    private string BaseOf(object? node, string baseUri) =>
        node is Dictionary<string, object?> obj ? _validator.Resolver.BaseFor(obj, baseUri) : baseUri;

    // Pass 1: optional nulls.
    private object? DropOptionalNulls(object? value, object? schema, string baseUri)
    {
        if (schema is not Dictionary<string, object?> schemaObj) return value;
        var b = BaseOf(schemaObj, baseUri);
        if (value is List<object?> list)
        {
            return MapItems(list, (item, index) =>
            {
                var itemSchema = ItemSchemaAt(schemaObj, index);
                return itemSchema is SchemaUndefined ? item : DropOptionalNulls(item, itemSchema, b);
            });
        }
        if (value is not Dictionary<string, object?> obj) return value;
        var hasPropertiesKeyword = SchemaValue.GetKeyword(schemaObj, "properties", out var propsValue);
        var properties = hasPropertiesKeyword && propsValue is Dictionary<string, object?> p ? p : new Dictionary<string, object?>();
        var patterns = SchemaValue.GetKeyword(schemaObj, "patternProperties", out var patsValue) && patsValue is Dictionary<string, object?> patsMap
            ? patsMap.Select(kv => (Regex: SchemaRegex.Compile(kv.Key), Schema: kv.Value)).ToList()
            : new List<(Regex Regex, object? Schema)>();
        var additional = SchemaValue.GetKeyword(schemaObj, "additionalProperties", out var additionalValue) &&
            additionalValue is Dictionary<string, object?> add ? add : null;
        if (patterns.Count == 0 && additional is null && !SchemaValue.IsSchemaObject(propsValue))
            return value;
        var required = new HashSet<string>(StringComparer.Ordinal);
        if (SchemaValue.GetKeyword(schemaObj, "required", out var reqValue) && reqValue is List<object?> reqList)
            foreach (var item in reqList)
                if (item is string s) required.Add(s);
        Dictionary<string, object?>? output = null;
        void Set(string key, object? next)
        {
            var current = output is not null
                ? (output.TryGetValue(key, out var currentValue) ? currentValue : SchemaUndefined.Value)
                : (obj.TryGetValue(key, out var original) ? original : SchemaUndefined.Value);
            if (SchemaValue.StrictEqual(next, current)) return;
            output ??= CopyMap(obj);
            output[key] = next;
        }
        foreach (var (key, property) in properties)
        {
            if (!obj.TryGetValue(key, out var original)) continue;
            var isRef = property is Dictionary<string, object?> propObj &&
                SchemaValue.GetKeyword(propObj, "$ref", out var refValue) && refValue is string;
            if (original is null && !required.Contains(key) && !isRef && Passes(property, b, null) == false)
            {
                output ??= CopyMap(obj);
                output.Remove(key);
                continue;
            }
            Set(key, DropOptionalNulls(original, property, b));
        }
        if (patterns.Count > 0 || additional is not null)
        {
            foreach (var key in obj.Keys.ToList())
            {
                var matched = properties.ContainsKey(key);
                foreach (var (regex, item) in patterns)
                {
                    if (!regex.IsMatch(key)) continue;
                    matched = true;
                    var current = output is not null
                        ? (output.TryGetValue(key, out var currentValue) ? currentValue : SchemaUndefined.Value)
                        : (obj.TryGetValue(key, out var original) ? original : SchemaUndefined.Value);
                    Set(key, DropOptionalNulls(current, item, b));
                }
                if (!matched && additional is not null)
                {
                    var original = obj.TryGetValue(key, out var originalValue) ? originalValue : SchemaUndefined.Value;
                    Set(key, DropOptionalNulls(original, additional, b));
                }
            }
        }
        return output ?? value;
    }

    // Pass 2: TypeBox's conversion rules.
    private object? Convert(object? node, string baseUri, object? value)
    {
        if (node is not Dictionary<string, object?> nodeObj) return value;
        var b = BaseOf(nodeObj, baseUri);
        if (SchemaValue.GetKeyword(nodeObj, "$ref", out var refValue) && refValue is string refText)
        {
            object? targetNode;
            string targetBase;
            try
            {
                (targetNode, targetBase) = _validator.Resolver.Resolve(refText, b);
            }
            catch
            {
                return value;
            }
            return targetNode is Dictionary<string, object?> targetObj
                ? Reenter(targetObj, targetBase, value, true)
                : value;
        }
        return ConvertNode(nodeObj, b, value);
    }

    private object? ConvertNode(Dictionary<string, object?> node, string baseUri, object? value)
    {
        if (SchemaValue.HasKeyword(node, "const"))
            return ConvertLiteral(SchemaValue.Keyword(node, "const"), value);
        if (SchemaValue.GetKeyword(node, "enum", out var enumValue) && enumValue is List<object?> enumValues)
            return ConvertEnum(node, enumValues, baseUri, value);
        if (SchemaValue.GetKeyword(node, "anyOf", out var anyOfValue) && anyOfValue is List<object?> anyOf)
            return ConvertUnion(node, anyOf, baseUri, value);
        if (SchemaValue.GetKeyword(node, "oneOf", out var oneOfValue) && oneOfValue is List<object?> oneOf)
            return ConvertUnion(node, oneOf, baseUri, value);
        if (SchemaValue.GetKeyword(node, "allOf", out var allOfValue) && allOfValue is List<object?> allOf)
        {
            var next = value;
            foreach (var member in allOf) next = Convert(member, baseUri, next);
            return ConvertMembers(node, baseUri, next);
        }
        if (SchemaValue.GetKeyword(node, "type", out var typeValue) && typeValue is string type)
        {
            return type switch
            {
                "string" => OrValue(TryString(value), value),
                "number" => OrValue(TryNumber(value), value),
                "integer" => TryNumber(value) is { Has: true } converted ? Math.Truncate((double)converted.Value!) : value,
                "boolean" => OrValue(TryBoolean(value), value),
                "null" => OrValue(TryNull(value), value),
                "bigint" => OrValue(TryBigInt(value), value),
                "undefined" => OrValue(TryUndefined(value), value),
                "array" => ConvertArray(node, baseUri, value),
                "object" => ConvertObject(node, baseUri, value),
                _ => value,
            };
        }
        var typeKeyword = SchemaValue.Keyword(node, "type");
        if (typeKeyword is SchemaUndefined)
        {
            if (SchemaValue.HasKeyword(node, "properties") || SchemaValue.HasKeyword(node, "patternProperties"))
                return ConvertObject(node, baseUri, value);
            if (SchemaValue.HasKeyword(node, "items") || SchemaValue.HasKeyword(node, "prefixItems"))
                return ConvertArray(node, baseUri, value);
        }
        return value;
    }

    private static object? OrValue(Converted converted, object? value) => converted.Has ? converted.Value : value;

    private object? ConvertEnum(Dictionary<string, object?> node, List<object?> values, string baseUri, object? value)
    {
        if (values.Any(member => SchemaValue.StrictEqual(member, value))) return value;
        foreach (var member in values)
        {
            var candidate = ConvertLiteral(member, value);
            if (!SchemaValue.StrictEqual(candidate, value) && Passes(node, baseUri, candidate) == true)
                return candidate;
        }
        return value;
    }

    private object? ConvertUnion(Dictionary<string, object?> node, List<object?> branches, string baseUri, object? value)
    {
        if (branches.Any(branch => Passes(branch, baseUri, value) == true))
            return ConvertMembers(node, baseUri, value);
        foreach (var branch in branches)
        {
            var candidate = ConvertMembers(node, baseUri, Convert(branch, baseUri, value));
            if (Passes(node, baseUri, candidate) == true) return candidate;
        }
        return ConvertMembers(node, baseUri, value);
    }

    private object? ConvertMembers(Dictionary<string, object?> node, string baseUri, object? value)
    {
        var declares = SchemaValue.HasKeyword(node, "properties") ||
            SchemaValue.HasKeyword(node, "patternProperties") ||
            SchemaValue.HasKeyword(node, "additionalProperties");
        return declares ? ConvertObject(node, baseUri, value) : value;
    }

    private object? ConvertArray(Dictionary<string, object?> node, string baseUri, object? value)
    {
        List<object?>? prefix = null;
        if (SchemaValue.GetKeyword(node, "items", out var itemsValue) && itemsValue is List<object?> itemList)
            prefix = itemList;
        else if (SchemaValue.GetKeyword(node, "prefixItems", out var prefixValue) && prefixValue is List<object?> prefixList)
            prefix = prefixList;
        if (prefix is not null)
        {
            if (value is not List<object?> list) return value;
            var rest = SchemaValue.GetKeyword(node, "items", out var itemsAgain) && itemsAgain is List<object?> ? SchemaValue.Undefined : SchemaValue.Keyword(node, "items");
            return MapItems(list, (item, index) =>
            {
                var schema = index < prefix.Count ? prefix[index] : rest;
                return schema is SchemaUndefined ? item : Convert(schema, baseUri, item);
            });
        }
        if (value is List<object?> valueList)
        {
            if (!SchemaValue.HasKeyword(node, "items")) return value;
            var itemSchema = SchemaValue.Keyword(node, "items");
            return MapItems(valueList, (item, _) => Convert(itemSchema, baseUri, item));
        }
        var single = SchemaValue.Keyword(node, "items");
        var wrapped = single is Dictionary<string, object?> itemObj ? Reenter(itemObj, baseUri, value, false) : value;
        return new List<object?> { wrapped };
    }

    private object? ConvertObject(Dictionary<string, object?> node, string baseUri, object? value)
    {
        if (value is not Dictionary<string, object?> obj) return value;
        var properties = SchemaValue.GetKeyword(node, "properties", out var propsValue) && propsValue is Dictionary<string, object?> p
            ? p : new Dictionary<string, object?>();
        var patterns = SchemaValue.GetKeyword(node, "patternProperties", out var patsValue) && patsValue is Dictionary<string, object?> patsMap
            ? patsMap.Select(kv => (Regex: SchemaRegex.Compile(kv.Key), Schema: kv.Value)).ToList()
            : new List<(Regex Regex, object? Schema)>();
        var additional = SchemaValue.GetKeyword(node, "additionalProperties", out var additionalValue) &&
            additionalValue is Dictionary<string, object?> add ? add : null;
        Dictionary<string, object?>? output = null;
        foreach (var (key, original) in obj)
        {
            if (original is SchemaUndefined) continue;
            var next = original;
            var matched = properties.TryGetValue(key, out var propertySchema);
            if (matched) next = Convert(propertySchema, baseUri, next);
            foreach (var (regex, schema) in patterns)
            {
                if (!regex.IsMatch(key)) continue;
                matched = true;
                next = Convert(schema, baseUri, next);
            }
            if (!matched && additional is not null) next = Convert(additional, baseUri, next);
            if (!SchemaValue.StrictEqual(next, original))
            {
                output ??= CopyMap(obj);
                output[key] = next;
            }
        }
        return output ?? value;
    }

    // Pass 3: primitive coercion by type.
    private object? CoerceTypes(object? value, object? schema, string baseUri)
    {
        if (schema is not Dictionary<string, object?> node) return value;
        var b = BaseOf(node, baseUri);
        var next = value;
        if (SchemaValue.GetKeyword(node, "allOf", out var allOfValue) && allOfValue is List<object?> allOf)
            foreach (var member in allOf) next = CoerceTypes(next, member, b);
        if (SchemaValue.GetKeyword(node, "anyOf", out var anyOfValue) && anyOfValue is List<object?> anyOf)
            next = CoerceUnion(next, anyOf, b);
        if (SchemaValue.GetKeyword(node, "oneOf", out var oneOfValue) && oneOfValue is List<object?> oneOf)
            next = CoerceUnion(next, oneOf, b);
        var types = TypesOf(node);
        var matchesUnionMember = types.Count > 1 && types.Any(type => MatchesType(next, type));
        if (types.Count > 0 && !matchesUnionMember)
        {
            foreach (var type in types)
            {
                var candidate = CoercePrimitive(next, type);
                if (!SchemaValue.StrictEqual(candidate, next))
                {
                    next = candidate;
                    break;
                }
            }
        }
        if (types.Contains("object") && next is Dictionary<string, object?> obj)
            next = CoerceProperties(obj, node, b);
        if (types.Contains("array") && next is List<object?> list)
            next = CoerceItems(list, node, b);
        return next;
    }

    private object? CoerceUnion(object? value, List<object?> branches, string baseUri)
    {
        foreach (var branch in branches)
            if (Passes(branch, baseUri, value) == true) return value;
        foreach (var branch in branches)
        {
            var coerced = CoerceTypes(value, branch, baseUri);
            if (Passes(branch, baseUri, coerced) == true) return coerced;
        }
        return value;
    }

    private object? CoerceProperties(Dictionary<string, object?> value, Dictionary<string, object?> schema, string baseUri)
    {
        var properties = SchemaValue.GetKeyword(schema, "properties", out var propsValue) && propsValue is Dictionary<string, object?> p
            ? p : new Dictionary<string, object?>();
        var patterns = SchemaValue.GetKeyword(schema, "patternProperties", out var patsValue) && patsValue is Dictionary<string, object?> patsMap
            ? patsMap.Select(kv => (Regex: SchemaRegex.Compile(kv.Key), Schema: kv.Value)).ToList()
            : new List<(Regex Regex, object? Schema)>();
        var additional = SchemaValue.GetKeyword(schema, "additionalProperties", out var additionalValue) &&
            additionalValue is Dictionary<string, object?> add ? add : null;
        Dictionary<string, object?>? output = null;
        void Set(string key, object? next)
        {
            var current = output is not null
                ? (output.TryGetValue(key, out var currentValue) ? currentValue : SchemaUndefined.Value)
                : (value.TryGetValue(key, out var original) ? original : SchemaUndefined.Value);
            if (SchemaValue.StrictEqual(next, current)) return;
            output ??= CopyMap(value);
            output[key] = next;
        }
        foreach (var (key, property) in properties)
            if (value.ContainsKey(key)) Set(key, CoerceTypes(value[key], property, baseUri));
        foreach (var (key, original) in value)
        {
            var matched = properties.ContainsKey(key);
            foreach (var (regex, item) in patterns)
            {
                if (!regex.IsMatch(key)) continue;
                matched = true;
                var current = output is not null
                    ? (output.TryGetValue(key, out var currentValue) ? currentValue : SchemaUndefined.Value)
                    : original;
                Set(key, CoerceTypes(current, item, baseUri));
            }
            if (!matched && additional is not null)
                Set(key, CoerceTypes(original, additional, baseUri));
        }
        return output ?? value;
    }

    private object? CoerceItems(List<object?> value, Dictionary<string, object?> schema, string baseUri)
    {
        return MapItems(value, (item, index) =>
        {
            var itemSchema = ItemSchemaAt(schema, index);
            return itemSchema is Dictionary<string, object?> ? CoerceTypes(item, itemSchema, baseUri) : item;
        });
    }

    private static object? ItemSchemaAt(Dictionary<string, object?> schema, int index)
    {
        if (SchemaValue.GetKeyword(schema, "items", out var itemsValue) && itemsValue is List<object?> items)
            return index < items.Count ? items[index] : SchemaValue.Undefined;
        if (SchemaValue.GetKeyword(schema, "prefixItems", out var prefixValue) && prefixValue is List<object?> prefix && index < prefix.Count)
            return prefix[index];
        return SchemaValue.Keyword(schema, "items");
    }

    private static object? MapItems(List<object?> items, Func<object?, int, object?> map)
    {
        List<object?>? output = null;
        for (var i = 0; i < items.Count; i++)
        {
            var next = map(items[i], i);
            if (SchemaValue.StrictEqual(next, items[i])) continue;
            output ??= new List<object?>(items);
            output[i] = next;
        }
        return output ?? items;
    }

    private static Dictionary<string, object?> CopyMap(Dictionary<string, object?> source)
    {
        var copy = new Dictionary<string, object?>(source.Count, StringComparer.Ordinal);
        foreach (var (key, value) in source) copy[key] = value;
        return copy;
    }

    private static List<string> TypesOf(Dictionary<string, object?> schema)
    {
        if (!SchemaValue.GetKeyword(schema, "type", out var typeValue)) return new List<string>();
        if (typeValue is string s) return new List<string> { s };
        if (typeValue is List<object?> list)
            return list.Where(x => x is string).Select(x => (string)x!).ToList();
        return new List<string>();
    }

    private static bool MatchesType(object? value, string type) => type switch
    {
        "number" => value is double d && double.IsFinite(d),
        "integer" => value is double i && double.IsFinite(i) && Math.Floor(i) == i,
        "boolean" => value is bool,
        "string" => value is string,
        "null" => value is null,
        "bigint" => value is BigInteger,
        "undefined" => value is SchemaUndefined,
        "array" => value is List<object?>,
        "object" => value is Dictionary<string, object?>,
        _ => false,
    };

    private static object? CoercePrimitive(object? value, string type)
    {
        switch (type)
        {
            case "number":
            case "integer":
                if (value is null) return 0d;
                if (value is string s && s.Trim().Length > 0)
                {
                    var parsed = JsStringToNumber(s);
                    if (type == "number" ? double.IsFinite(parsed) : double.IsFinite(parsed) && Math.Floor(parsed) == parsed)
                        return parsed;
                }
                if (value is bool b) return b ? 1d : 0d;
                return value;
            case "boolean":
                if (value is null) return false;
                if (SchemaValue.StrictEqual(value, "true") || SchemaValue.StrictEqual(value, 1d)) return true;
                if (SchemaValue.StrictEqual(value, "false") || SchemaValue.StrictEqual(value, 0d)) return false;
                return value;
            case "string":
                if (value is null) return "";
                if (value is double d) return SchemaValue.JsNumberString(d);
                if (value is bool bs) return bs ? "true" : "false";
                return value;
            case "null":
                return SchemaValue.StrictEqual(value, "") || SchemaValue.StrictEqual(value, 0d) || SchemaValue.StrictEqual(value, false)
                    ? null : value;
            default:
                return value;
        }
    }

    private static object? ConvertLiteral(object? literal, object? value)
    {
        if (SchemaValue.StrictEqual(literal, value)) return value;
        Converted result = literal switch
        {
            string => TryString(value),
            double => TryNumber(value),
            bool => TryBoolean(value),
            BigInteger => TryBigInt(value),
            _ => Converted.None,
        };
        return result.Has && SchemaValue.StrictEqual(result.Value, literal) ? result.Value : value;
    }

    private static Converted TryString(object? value)
    {
        if (value is BigInteger bi) return Converted.Some(bi.ToString(CultureInfo.InvariantCulture));
        if (value is bool b) return Converted.Some(b ? "true" : "false");
        if (value is double d && double.IsFinite(d)) return Converted.Some(SchemaValue.JsNumberString(d));
        if (value is null) return Converted.Some("null");
        if (value is string s) return Converted.Some(s);
        if (value is SchemaUndefined) return Converted.Some("");
        return Converted.None;
    }

    private static Converted TryNumber(object? value)
    {
        if (value is BigInteger big)
            return big >= MinSafeInteger && big <= MaxSafeInteger
                ? Converted.Some((double)big) : Converted.None;
        if (value is bool b) return Converted.Some(b ? 1d : 0d);
        if (value is double number && double.IsFinite(number)) return Converted.Some(number);
        if (value is null or SchemaUndefined) return Converted.Some(0d);
        if (value is not string s) return Converted.None;
        var coerced = JsStringToNumber(s);
        if (double.IsFinite(coerced)) return Converted.Some(coerced);
        var lowercase = s.ToLowerInvariant();
        if (lowercase == "false") return Converted.Some(0d);
        if (lowercase == "true") return Converted.Some(1d);
        var bigFromString = BigIntOfString(s);
        return bigFromString is not null && bigFromString >= MinSafeInteger && bigFromString <= MaxSafeInteger
            ? Converted.Some((double)bigFromString.Value) : Converted.None;
    }

    private static BigInteger? BigIntOfString(string value)
    {
        if (BigIntSuffix.IsMatch(value)) return BigInteger.Parse(value[..^1], CultureInfo.InvariantCulture);
        if (BigIntDecimal.IsMatch(value))
        {
            var head = value.Split('.')[0];
            return BigInteger.Parse(head, CultureInfo.InvariantCulture);
        }
        if (BigIntInteger.IsMatch(value)) return BigInteger.Parse(value, CultureInfo.InvariantCulture);
        return null;
    }

    private static Converted TryBigInt(object? value)
    {
        if (value is BigInteger b) return Converted.Some(b);
        if (value is bool bv) return Converted.Some(bv ? BigInteger.One : BigInteger.Zero);
        if (value is double d && double.IsFinite(d)) return Converted.Some(new BigInteger(Math.Truncate(d)));
        if (value is null or SchemaUndefined) return Converted.Some(BigInteger.Zero);
        if (value is not string s) return Converted.None;
        var big = BigIntOfString(s);
        if (big is not null) return Converted.Some(big.Value);
        var lowercase = s.ToLowerInvariant();
        if (lowercase == "false") return Converted.Some(BigInteger.Zero);
        if (lowercase == "true") return Converted.Some(BigInteger.One);
        return Converted.None;
    }

    private static Converted TryUndefined(object? value)
    {
        if (value is SchemaUndefined or null) return Converted.Some(SchemaUndefined.Value);
        if (value is BigInteger b && b == 0) return Converted.Some(SchemaUndefined.Value);
        if (value is bool bv && !bv) return Converted.Some(SchemaUndefined.Value);
        if (value is double d && d == 0) return Converted.Some(SchemaUndefined.Value);
        if (value is not string s) return Converted.None;
        var lowercase = s.ToLowerInvariant();
        return lowercase is "undefined" or "null" || s.Length == 0 || s == "0"
            ? Converted.Some(SchemaUndefined.Value) : Converted.None;
    }

    private static Converted TryBoolean(object? value)
    {
        if (value is BigInteger b)
            return b == 0 ? Converted.Some(false) : b == 1 ? Converted.Some(true) : Converted.None;
        if (value is bool bv) return Converted.Some(bv);
        if (value is double d && double.IsFinite(d))
            return d == 0 ? Converted.Some(false) : d == 1 ? Converted.Some(true) : Converted.None;
        if (value is null or SchemaUndefined) return Converted.Some(false);
        if (value is not string s) return Converted.None;
        var lowercase = s.ToLowerInvariant();
        if (lowercase == "false" || s == "0") return Converted.Some(false);
        if (lowercase == "true" || s == "1") return Converted.Some(true);
        return Converted.None;
    }

    private static Converted TryNull(object? value)
    {
        if (value is BigInteger b) return b == 0 ? Converted.Some(null) : Converted.None;
        if (value is bool bv) return !bv ? Converted.Some(null) : Converted.None;
        if (value is double d && double.IsFinite(d)) return d == 0 ? Converted.Some(null) : Converted.None;
        if (value is null or SchemaUndefined) return Converted.Some(null);
        if (value is not string s) return Converted.None;
        var lowercase = s.ToLowerInvariant();
        return lowercase is "undefined" or "null" || s.Length == 0 || s == "0"
            ? Converted.Some(null) : Converted.None;
    }

    private static double JsStringToNumber(string value)
    {
        var trimmed = TrimJs(value);
        if (trimmed.Length == 0) return 0;
        if (trimmed == "Infinity" || trimmed == "+Infinity") return double.PositiveInfinity;
        if (trimmed == "-Infinity") return double.NegativeInfinity;
        if (HexNumber.IsMatch(trimmed))
        {
            var parsed = BigInteger.Parse("0" + trimmed[2..], NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture);
            return (double)parsed;
        }
        if (BinaryNumber.IsMatch(trimmed))
        {
            BigInteger parsed = 0;
            foreach (var c in trimmed[2..]) parsed = parsed * 2 + (c == '1' ? 1 : 0);
            return (double)parsed;
        }
        if (OctalNumber.IsMatch(trimmed))
        {
            BigInteger parsed = 0;
            foreach (var c in trimmed[2..]) parsed = parsed * 8 + (c - '0');
            return (double)parsed;
        }
        if (!DecimalNumber.IsMatch(trimmed)) return double.NaN;
        return double.TryParse(trimmed, NumberStyles.Float, CultureInfo.InvariantCulture, out var result)
            ? result : double.NaN;
    }

    private static string TrimJs(string value)
    {
        var start = 0;
        var end = value.Length;
        while (start < end && IsJsWhitespace(value[start])) start++;
        while (end > start && IsJsWhitespace(value[end - 1])) end--;
        return value[start..end];
    }

    private static bool IsJsWhitespace(char c) =>
        char.IsWhiteSpace(c) || c == '\ufeff';
}
