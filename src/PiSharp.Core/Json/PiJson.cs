using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace PiSharp.Core.Json;

/// <summary>JSON helpers that preserve Pi's loose, untagged wire format (JSON.stringify compatible where needed).</summary>
public static class PiJson
{
    public static readonly JsonSerializerOptions CompactOptions = new()
    {
        WriteIndented = false,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public static readonly JsonSerializerOptions IndentedOptions = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public static readonly JsonDocumentOptions DocumentOptions = new()
    {
        AllowTrailingCommas = false,
        CommentHandling = JsonCommentHandling.Disallow,
    };

    public static string Stringify(JsonNode? node, bool indented = false)
    {
        var sb = new StringBuilder();
        WriteJsonNode(sb, node, indented, 0);
        return sb.ToString();
    }

    private static void WriteJsonNode(StringBuilder sb, JsonNode? node, bool indented, int depth)
    {
        switch (node)
        {
            case null:
                sb.Append("null");
                return;
            case JsonObject obj:
                if (obj.Count == 0) { sb.Append("{}"); return; }
                sb.Append('{');
                if (indented) sb.Append('\n');
                var firstProp = true;
                foreach (var (key, value) in obj)
                {
                    if (!firstProp) { sb.Append(','); if (indented) sb.Append('\n'); }
                    firstProp = false;
                    if (indented) sb.Append(' ', (depth + 1) * 2);
                    AppendJsonString(sb, key);
                    sb.Append(indented ? ": " : ":");
                    WriteJsonNode(sb, value, indented, depth + 1);
                }
                if (indented) { sb.Append('\n'); sb.Append(' ', depth * 2); }
                sb.Append('}');
                return;
            case JsonArray arr:
                if (arr.Count == 0) { sb.Append("[]"); return; }
                sb.Append('[');
                if (indented) sb.Append('\n');
                for (var i = 0; i < arr.Count; i++)
                {
                    if (i > 0) { sb.Append(','); if (indented) sb.Append('\n'); }
                    if (indented) sb.Append(' ', (depth + 1) * 2);
                    WriteJsonNode(sb, arr[i], indented, depth + 1);
                }
                if (indented) { sb.Append('\n'); sb.Append(' ', depth * 2); }
                sb.Append(']');
                return;
            case JsonValue value:
                if (value.TryGetValue<string>(out var text)) { AppendJsonString(sb, text); return; }
                if (value.TryGetValue<JsonElement>(out var element) && element.ValueKind == JsonValueKind.String)
                {
                    AppendJsonString(sb, element.GetString() ?? "");
                    return;
                }
                sb.Append(value.ToJsonString(CompactOptions));
                return;
            default:
                sb.Append(node.ToJsonString(CompactOptions));
                return;
        }
    }

    private static void AppendJsonString(StringBuilder sb, string value)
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
                        sb.Append("\\u");
                        sb.Append(((int)c).ToString("x4", CultureInfo.InvariantCulture));
                    }
                    else if (char.IsHighSurrogate(c))
                    {
                        if (i + 1 < value.Length && char.IsLowSurrogate(value[i + 1]))
                        {
                            sb.Append(c);
                            sb.Append(value[++i]);
                        }
                        else
                        {
                            sb.Append("\\u");
                            sb.Append(((int)c).ToString("x4", CultureInfo.InvariantCulture));
                        }
                    }
                    else if (char.IsLowSurrogate(c))
                    {
                        sb.Append("\\u");
                        sb.Append(((int)c).ToString("x4", CultureInfo.InvariantCulture));
                    }
                    else sb.Append(c);
                    break;
            }
        }
        sb.Append('"');
    }

    public static string DescribeJsonParseError(string text, Exception fallback)
    {
        var inString = false;
        var escape = false;
        var line = 1;
        var lineStart = 0;
        var stack = new Stack<char>();
        var expectProperty = false;
        var commaDepth = -1;
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (inString)
            {
                if (escape) escape = false;
                else if (c == '\\') escape = true;
                else if (c == '"') inString = false;
                if (c == '\n') { line++; lineStart = i + 1; }
                continue;
            }
            if (c == '\n') { line++; lineStart = i + 1; continue; }
            if (char.IsWhiteSpace(c)) continue;
            if (stack.Count > 0 && stack.Peek() == '{' && expectProperty)
            {
                if (c == '}')
                {
                    if (commaDepth == stack.Count)
                        return $"Expected double-quoted property name in JSON at position {i} (line {line} column {i - lineStart + 1})";
                    stack.Pop(); expectProperty = false; commaDepth = -1; continue;
                }
                if (c != '"')
                {
                    var message = commaDepth == stack.Count ? "Expected double-quoted property name" : "Expected property name or '}'";
                    return $"{message} in JSON at position {i} (line {line} column {i - lineStart + 1})";
                }
                expectProperty = false;
                inString = true;
                continue;
            }
            if (c == '"') { inString = true; continue; }
            if (c == '{') { stack.Push('{'); expectProperty = true; commaDepth = -1; continue; }
            if (c == '[') { stack.Push('['); expectProperty = false; commaDepth = -1; continue; }
            if (c == '}' || c == ']') { if (stack.Count > 0) stack.Pop(); expectProperty = stack.Count > 0 && stack.Peek() == '{' ? false : false; commaDepth = -1; continue; }
            if (c == ',' && stack.Count > 0 && stack.Peek() == '{') { expectProperty = true; commaDepth = stack.Count; continue; }
            if (c == ':' && stack.Count > 0 && stack.Peek() == '{') { expectProperty = false; commaDepth = -1; continue; }
        }
        if (inString)
        {
            var pos = text.Length;
            return $"Unterminated string in JSON at position {pos} (line {line} column {pos - lineStart + 1})";
        }
        if (stack.Count > 0 || text.TrimEnd().EndsWith(':') || text.TrimEnd().EndsWith(','))
            return "Unexpected end of JSON input";
        return fallback.Message;
    }

    public static JsonNode? Parse(string text)
    {
        using var doc = JsonDocument.Parse(text, DocumentOptions);
        return JsonNode.Parse(doc.RootElement.GetRawText());
    }

    public static JsonObject RequireObject(JsonNode? node, string what)
    {
        if (node is JsonObject obj) return obj;
        throw new InvalidOperationException($"{what} must be a JSON object");
    }

    public static JsonArray RequireArray(JsonNode? node, string what)
    {
        if (node is JsonArray arr) return arr;
        throw new InvalidOperationException($"{what} must be a JSON array");
    }

    public static string? Str(JsonObject? obj, string name)
    {
        if (obj is null || !obj.TryGetPropertyValue(name, out var value) || value is null) return null;
        if (value is JsonValue v && v.TryGetValue<string>(out var s)) return s;
        return value.ToJsonString(CompactOptions).Trim('"');
    }

    public static bool? Bool(JsonObject? obj, string name)
    {
        if (obj is null || !obj.TryGetPropertyValue(name, out var value) || value is null) return null;
        if (value is JsonValue v && v.TryGetValue<bool>(out var b)) return b;
        return null;
    }

    public static long? Long(JsonObject? obj, string name)
    {
        if (obj is null || !obj.TryGetPropertyValue(name, out var value) || value is null) return null;
        return ToLong(value);
    }

    public static double? Double(JsonObject? obj, string name)
    {
        if (obj is null || !obj.TryGetPropertyValue(name, out var value) || value is null) return null;
        return ToDouble(value);
    }

    public static long? ToLong(JsonNode? node)
    {
        if (node is not JsonValue v) return null;
        if (v.TryGetValue<long>(out var l)) return l;
        if (v.TryGetValue<int>(out var i)) return i;
        if (v.TryGetValue<double>(out var d)) return (long)d;
        if (v.TryGetValue<decimal>(out var m)) return (long)m;
        if (v.TryGetValue<string>(out var s) && long.TryParse(s, CultureInfo.InvariantCulture, out var parsed)) return parsed;
        return null;
    }

    public static double? ToDouble(JsonNode? node)
    {
        if (node is not JsonValue v) return null;
        if (v.TryGetValue<double>(out var d)) return d;
        if (v.TryGetValue<long>(out var l)) return l;
        if (v.TryGetValue<decimal>(out var m)) return (double)m;
        if (v.TryGetValue<string>(out var s) && double.TryParse(s, CultureInfo.InvariantCulture, out var parsed)) return parsed;
        return null;
    }

    public static JsonObject? Obj(JsonObject? obj, string name) =>
        obj is not null && obj.TryGetPropertyValue(name, out var value) ? value as JsonObject : null;

    public static JsonArray? Arr(JsonObject? obj, string name) =>
        obj is not null && obj.TryGetPropertyValue(name, out var value) ? value as JsonArray : null;

    public static JsonNode? Clone(JsonNode? node) => node?.DeepClone();

    public static JsonObject CloneObject(JsonObject obj) => (JsonObject)obj.DeepClone();

    public static string Base64(byte[] bytes) => Convert.ToBase64String(bytes);

    /// <summary>Node's Buffer.byteLength(text, "utf-8").</summary>
    public static int Utf8Bytes(string text) => Encoding.UTF8.GetByteCount(text);

    public static int Utf16Length(string text) => text.Length;

    public static JsonArray ToJsonArray(IEnumerable<JsonNode?> nodes)
    {
        var arr = new JsonArray();
        foreach (var node in nodes) arr.Add(node);
        return arr;
    }

    public static string TimestampIso(DateTime? utc = null)
    {
        var dt = utc ?? DateTime.UtcNow;
        return dt.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);
    }

    public static long NowMs() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

    public static string ShortHash(string text)
    {
        unchecked
        {
            uint h1 = 0xdeadbeef;
            uint h2 = 0x41c6ce57;
            foreach (var ch in text)
            {
                h1 = (h1 ^ ch) * 2654435761u;
                h2 = (h2 ^ ch) * 1597334677u;
            }
            h1 = ((h1 ^ (h1 >> 16)) * 2246822507u) ^ ((h2 ^ (h2 >> 13)) * 3266489909u);
            h2 = ((h2 ^ (h2 >> 16)) * 2246822507u) ^ ((h1 ^ (h1 >> 13)) * 3266489909u);
            static string Base36(uint value)
            {
                if (value == 0) return "0";
                const string digits = "0123456789abcdefghijklmnopqrstuvwxyz";
                var chars = new List<char>();
                while (value > 0) { chars.Add(digits[(int)(value % 36)]); value /= 36; }
                chars.Reverse();
                return new string(chars.ToArray());
            }
            return Base36(h2) + Base36(h1);
        }
    }

    public static string RandomHex(int bytes) => Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(bytes)).ToLowerInvariant();

    public static string UuidV7()
    {
        var ms = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        Span<byte> b = stackalloc byte[16];
        System.Security.Cryptography.RandomNumberGenerator.Fill(b);
        b[0] = (byte)(ms >> 40);
        b[1] = (byte)(ms >> 32);
        b[2] = (byte)(ms >> 24);
        b[3] = (byte)(ms >> 16);
        b[4] = (byte)(ms >> 8);
        b[5] = (byte)ms;
        b[6] = (byte)((b[6] & 0x0F) | 0x70);
        b[8] = (byte)((b[8] & 0x3F) | 0x80);
        return $"{b[0]:x2}{b[1]:x2}{b[2]:x2}{b[3]:x2}-{b[4]:x2}{b[5]:x2}-{b[6]:x2}{b[7]:x2}-{b[8]:x2}{b[9]:x2}-{b[10]:x2}{b[11]:x2}{b[12]:x2}{b[13]:x2}{b[14]:x2}{b[15]:x2}";
    }
}
