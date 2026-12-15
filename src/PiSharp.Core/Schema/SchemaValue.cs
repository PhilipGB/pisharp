using System.Collections;
using System.Globalization;
using System.Numerics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace PiSharp.Core.Schema;

/// <summary>Marker for JavaScript's <c>undefined</c>, used by schema values outside plain JSON.</summary>
public sealed class SchemaUndefined
{
    private SchemaUndefined() { }
    public static SchemaUndefined Value { get; } = new();
    public override string ToString() => "undefined";
}

/// <summary>Runtime value helpers for JSON Schema validation (JavaScript value semantics).</summary>
public static class SchemaValue
{
    public static object Undefined => SchemaUndefined.Value;

    /// <summary>Converts a JSON node into the runtime model: null, bool, string, double, Dictionary, List.</summary>
    public static object? FromJson(JsonNode? node)
    {
        if (node is null) return null;
        if (node is JsonObject obj)
        {
            var map = new Dictionary<string, object?>(StringComparer.Ordinal);
            foreach (var (key, itemNode) in obj) map[key] = FromJson(itemNode);
            return map;
        }
        if (node is JsonArray arr)
        {
            var list = new List<object?>(arr.Count);
            foreach (var item in arr) list.Add(FromJson(item));
            return list;
        }
        if (node is JsonValue value)
        {
            if (value.TryGetValue<string>(out var s)) return s;
            if (value.TryGetValue<bool>(out var b)) return b;
            if (value.TryGetValue<double>(out var d)) return d;
            if (value.TryGetValue<long>(out var l)) return (double)l;
            if (value.TryGetValue<int>(out var i)) return (double)i;
            if (value.TryGetValue<decimal>(out var m)) return (double)m;
            if (value.TryGetValue<JsonElement>(out var element)) return FromElement(element);
            if (value.TryGetValue<object>(out var raw) && raw is not null) return raw;
        }
        return null;
    }

    public static object? FromElement(JsonElement element)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Null:
            case JsonValueKind.Undefined:
                return null;
            case JsonValueKind.True:
                return true;
            case JsonValueKind.False:
                return false;
            case JsonValueKind.String:
                return element.GetString();
            case JsonValueKind.Number:
                if (element.TryGetDouble(out var d)) return d;
                return 0d;
            case JsonValueKind.Array:
            {
                var list = new List<object?>();
                foreach (var item in element.EnumerateArray()) list.Add(FromElement(item));
                return list;
            }
            case JsonValueKind.Object:
            {
                var map = new Dictionary<string, object?>(StringComparer.Ordinal);
                foreach (var prop in element.EnumerateObject()) map[prop.Name] = FromElement(prop.Value);
                return map;
            }
            default:
                return null;
        }
    }

    /// <summary>Normalizes JsonNode/JsonElement/primitive CLR values into the runtime model.</summary>
    public static object? Normalize(object? value)
    {
        switch (value)
        {
            case null:
                return null;
            case JsonNode node:
                return FromJson(node);
            case JsonElement element:
                return FromElement(element);
            case string:
            case bool:
            case double:
            case BigInteger:
            case byte[]:
            case SchemaUndefined:
                return value;
            case int i:
                return (double)i;
            case long l:
                return (double)l;
            case float f:
                return (double)f;
            case decimal m:
                return (double)m;
            case Dictionary<string, object?>:
                return value;
            case IReadOnlyDictionary<string, object?> ro:
            {
                var map = new Dictionary<string, object?>(ro.Count, StringComparer.Ordinal);
                foreach (var (k, v) in ro) map[k] = Normalize(v);
                return map;
            }
            case IDictionary<string, object?> dict:
            {
                var map = new Dictionary<string, object?>(dict.Count, StringComparer.Ordinal);
                foreach (var (k, v) in dict) map[k] = Normalize(v);
                return map;
            }
            case IDictionary nonGeneric:
            {
                var map = new Dictionary<string, object?>(nonGeneric.Count, StringComparer.Ordinal);
                foreach (DictionaryEntry entry in nonGeneric)
                    map[Convert.ToString(entry.Key, CultureInfo.InvariantCulture) ?? ""] = Normalize(entry.Value);
                return map;
            }
            case List<object?>:
                return value;
            case IList<object?> list:
                return new List<object?>(list.Select(Normalize));
            case IList nonGenericList when value is not string && value is not byte[]:
            {
                var result = new List<object?>(nonGenericList.Count);
                foreach (var item in nonGenericList) result.Add(Normalize(item));
                return result;
            }
            default:
                return value;
        }
    }

    public static Dictionary<string, object?>? Obj(object? value) => value as Dictionary<string, object?>;

    public static List<object?>? Arr(object? value)
    {
        if (value is List<object?> list) return list;
        if (value is IList<object?> other) return other.ToList();
        return null;
    }

    public static bool IsObject(object? value) => value is Dictionary<string, object?>;

    public static bool IsFiniteNumber(object? value) => value is double d && double.IsFinite(d);

    public static bool IsIntegerNumber(object? value) => value is double d && double.IsFinite(d) && Math.Floor(d) == d;

    public static bool IsNumber(object? value) => value is double;

    public static bool IsBigInt(object? value) => value is BigInteger;

    public static bool IsBool(object? value) => value is bool;

    public static bool IsString(object? value) => value is string;

    public static bool IsNull(object? value) => value is null;

    public static bool IsArray(object? value) => value is List<object?>;

    public static bool IsBytes(object? value) => value is byte[];

    public static bool IsUndefined(object? value) => value is SchemaUndefined;

    public static bool GetKeyword(Dictionary<string, object?> node, string key, out object? value)
    {
        if (node.TryGetValue(key, out var found) && !IsUndefined(found))
        {
            value = found;
            return true;
        }
        value = null;
        return false;
    }

    public static bool HasKeyword(Dictionary<string, object?> node, string key) =>
        node.TryGetValue(key, out var value) && !IsUndefined(value);

    public static object? Keyword(Dictionary<string, object?> node, string key) =>
        node.TryGetValue(key, out var value) && !IsUndefined(value) ? value : Undefined;

    public static bool IsSchemaObject(object? value) => value is Dictionary<string, object?>;

    public static bool IsSchemaBoolean(object? value) => value is bool;

    public static string JsTypeName(object? value) => value switch
    {
        null => "null",
        bool => "boolean",
        string => "string",
        double d when double.IsFinite(d) && Math.Floor(d) == d => "integer",
        double d when !double.IsFinite(d) => JsNumberString(d),
        double => "number",
        BigInteger => "bigint",
        byte[] => "bytes",
        List<object?> => "array",
        Dictionary<string, object?> => "object",
        SchemaUndefined => "undefined",
        _ => "object",
    };

    public static string JsNumberString(double d)
    {
        if (double.IsNaN(d)) return "NaN";
        if (double.IsPositiveInfinity(d)) return "Infinity";
        if (double.IsNegativeInfinity(d)) return "-Infinity";
        if (d == 0) return "0";
        var negative = d < 0;
        var abs = Math.Abs(d);
        var raw = abs.ToString("R", CultureInfo.InvariantCulture);
        var (mantissa, exponent) = SplitExponent(raw);
        // Convert between plain and exponent forms using ECMAScript thresholds.
        if (exponent >= -6 && exponent < 21)
        {
            var plain = ToPlainDecimal(mantissa, exponent);
            return negative ? "-" + plain : plain;
        }
        var normalizedMantissa = mantissa;
        var expSign = exponent >= 0 ? "+" : "-";
        var expText = Math.Abs(exponent).ToString(CultureInfo.InvariantCulture);
        return $"{(negative ? "-" : "")}{normalizedMantissa}e{expSign}{expText}";
    }

    private static (string Mantissa, int Exponent) SplitExponent(string raw)
    {
        var eIndex = raw.IndexOfAny(['E', 'e']);
        string mantissa;
        int exp;
        if (eIndex >= 0)
        {
            mantissa = raw[..eIndex];
            exp = int.Parse(raw[(eIndex + 1)..], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture);
        }
        else
        {
            mantissa = raw;
            exp = 0;
        }
        var dot = mantissa.IndexOf('.');
        int fractionDigits = 0;
        if (dot >= 0)
        {
            fractionDigits = mantissa.Length - dot - 1;
            mantissa = mantissa[..dot] + mantissa[(dot + 1)..];
        }
        // Strip leading zeroes (but keep at least one digit) and trailing zeroes in the significant digits.
        mantissa = mantissa.TrimStart('0');
        if (mantissa.Length == 0) return ("0", 0);
        var originalLength = mantissa.Length;
        mantissa = mantissa.TrimEnd('0');
        var stripped = originalLength - mantissa.Length;
        exp += fractionDigits * -1 + stripped;
        return (mantissa, exp);
    }

    private static string ToPlainDecimal(string digits, int exponent)
    {
        // value = digits * 10^exponent
        var point = digits.Length + exponent;
        if (point <= 0) return "0." + new string('0', -point) + digits;
        if (point >= digits.Length) return digits + new string('0', point - digits.Length);
        return digits[..point] + "." + digits[point..];
    }

    public static string JsonStringify(object? value)
    {
        var sb = new StringBuilder();
        if (!WriteJson(sb, value)) return "undefined";
        return sb.ToString();
    }

    private static bool WriteJson(StringBuilder sb, object? value)
    {
        switch (value)
        {
            case null:
                sb.Append("null");
                return true;
            case SchemaUndefined:
                return false;
            case bool b:
                sb.Append(b ? "true" : "false");
                return true;
            case string s:
                WriteJsonString(sb, s);
                return true;
            case double d:
                if (double.IsNaN(d) || double.IsInfinity(d)) sb.Append("null");
                else sb.Append(JsNumberString(d));
                return true;
            case BigInteger:
                sb.Append("null");
                return true;
            case byte[] bytes:
            {
                sb.Append('{');
                for (var i = 0; i < bytes.Length; i++)
                {
                    if (i > 0) sb.Append(',');
                    sb.Append('"').Append(i.ToString(CultureInfo.InvariantCulture)).Append("\":").Append(bytes[i].ToString(CultureInfo.InvariantCulture));
                }
                sb.Append('}');
                return true;
            }
            case List<object?> list:
            {
                sb.Append('[');
                for (var i = 0; i < list.Count; i++)
                {
                    if (i > 0) sb.Append(',');
                    if (!WriteJson(sb, list[i])) sb.Append("null");
                }
                sb.Append(']');
                return true;
            }
            case Dictionary<string, object?> map:
            {
                sb.Append('{');
                var first = true;
                foreach (var (key, item) in map)
                {
                    if (item is SchemaUndefined) continue;
                    if (!first) sb.Append(',');
                    first = false;
                    WriteJsonString(sb, key);
                    sb.Append(':');
                    if (!WriteJson(sb, item)) sb.Append("null");
                }
                sb.Append('}');
                return true;
            }
            default:
                WriteJsonString(sb, Convert.ToString(value, CultureInfo.InvariantCulture) ?? "");
                return true;
        }
    }

    public static void WriteJsonString(StringBuilder sb, string value)
    {
        sb.Append('"');
        for (var i = 0; i < value.Length; i++)
        {
            var c = value[i];
            switch (c)
            {
                case '"': sb.Append("\\\""); break;
                case '\\': sb.Append("\\\\"); break;
                case '\b': sb.Append("\\b"); break;
                case '\f': sb.Append("\\f"); break;
                case '\n': sb.Append("\\n"); break;
                case '\r': sb.Append("\\r"); break;
                case '\t': sb.Append("\\t"); break;
                default:
                    if (c < 0x20)
                    {
                        sb.Append("\\u").Append(((int)c).ToString("x4", CultureInfo.InvariantCulture));
                    }
                    else if (char.IsHighSurrogate(c))
                    {
                        if (i + 1 < value.Length && char.IsLowSurrogate(value[i + 1]))
                        {
                            sb.Append(c).Append(value[++i]);
                        }
                        else
                        {
                            sb.Append("\\u").Append(((int)c).ToString("x4", CultureInfo.InvariantCulture));
                        }
                    }
                    else if (char.IsLowSurrogate(c))
                    {
                        sb.Append("\\u").Append(((int)c).ToString("x4", CultureInfo.InvariantCulture));
                    }
                    else sb.Append(c);
                    break;
            }
        }
        sb.Append('"');
    }

    public static bool StrictEqual(object? a, object? b)
    {
        if (a is null && b is null) return true;
        if (a is null || b is null) return false;
        if (a is double da && b is double db) return da == db;
        if (a is string sa && b is string sb) return string.Equals(sa, sb, StringComparison.Ordinal);
        if (a is bool ba && b is bool bb) return ba == bb;
        if (a is BigInteger ia && b is BigInteger ib) return ia == ib;
        return ReferenceEquals(a, b);
    }

    public static bool DeepEqual(object? a, object? b)
    {
        if (StrictEqual(a, b)) return true;
        if (a is null || b is null) return false;
        if (a is List<object?> la && b is List<object?> lb)
        {
            if (la.Count != lb.Count) return false;
            for (var i = 0; i < la.Count; i++) if (!DeepEqual(la[i], lb[i])) return false;
            return true;
        }
        if (a is List<object?> || b is List<object?>) return false;
        if (a is byte[] xa && b is byte[] xb)
        {
            if (xa.Length != xb.Length) return false;
            for (var i = 0; i < xa.Length; i++) if (xa[i] != xb[i]) return false;
            return true;
        }
        if (a is Dictionary<string, object?> ma && b is Dictionary<string, object?> mb)
        {
            if (ma.Count != mb.Count) return false;
            foreach (var (key, value) in ma)
            {
                if (!mb.TryGetValue(key, out var other)) return false;
                if (!DeepEqual(value, other)) return false;
            }
            return true;
        }
        if (a is Dictionary<string, object?> || b is Dictionary<string, object?>) return false;
        return false;
    }

    public static int CodePoints(string s)
    {
        var n = 0;
        for (var i = 0; i < s.Length; i++, n++)
        {
            var c = s[i];
            if (c >= 0xd800 && c <= 0xdbff && i + 1 < s.Length)
            {
                var next = s[i + 1];
                if (next >= 0xdc00 && next <= 0xdfff) i++;
            }
        }
        return n;
    }
}
