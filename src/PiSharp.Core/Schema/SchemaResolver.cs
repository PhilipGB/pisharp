using System.Globalization;
using System.Text;

namespace PiSharp.Core.Schema;

public sealed class SchemaCompileOptions
{
    public string Draft { get; init; } = "2020-12";
    public IReadOnlyDictionary<string, Func<string, bool>>? Formats { get; init; }
    public IReadOnlyDictionary<string, object?>? Schemas { get; init; }
    public string UnresolvedRefs { get; init; } = "throw";
    public bool Coerce { get; init; }
}

internal static class SchemaUri
{
    public const string DefaultBase = "https://json-schema.invalid/root.json";

    public static string DocumentOf(string uri)
    {
        var hash = uri.IndexOf('#');
        return hash < 0 ? uri : uri[..hash];
    }

    public static string ResolveUri(string reference, string baseUri)
    {
        try
        {
            return Resolve(reference, baseUri);
        }
        catch
        {
            return reference.StartsWith('#') ? DocumentOf(baseUri) + reference : reference;
        }
    }

    private sealed record Parsed(string Scheme, bool HasAuthority, string Authority, string Path, string? Query, string? Fragment);

    private static string Resolve(string reference, string baseUri)
    {
        if (TryAbsolute(reference, out var refParsed)) return Compose(refParsed, true);
        if (!TryAbsolute(baseUri, out var baseParsed)) throw new UriFormatException("invalid base");
        if (reference.Length == 0)
            return Compose(baseParsed with { Fragment = null }, true);
        if (reference.StartsWith('#'))
            return Compose(baseParsed with { Fragment = reference[1..] }, true);
        if (reference.StartsWith('?'))
        {
            var q = reference[1..];
            var hash = q.IndexOf('#');
            string? directQuery = hash >= 0 ? q[..hash] : q;
            string? directFragment = hash >= 0 ? q[(hash + 1)..] : null;
            return Compose(baseParsed with { Query = directQuery, Fragment = directFragment }, true);
        }
        if (reference.StartsWith("//"))
        {
            if (!TryAbsolute(baseParsed.Scheme + ":" + reference, out var network)) throw new UriFormatException("invalid network path");
            return Compose(network, true);
        }
        // Split reference path/query/fragment.
        string refPath = reference;
        string? refQuery = null;
        string? refFragment = null;
        var hashIndex = refPath.IndexOf('#');
        if (hashIndex >= 0)
        {
            refFragment = refPath[(hashIndex + 1)..];
            refPath = refPath[..hashIndex];
        }
        var queryIndex = refPath.IndexOf('?');
        if (queryIndex >= 0)
        {
            refQuery = refPath[(queryIndex + 1)..];
            refPath = refPath[..queryIndex];
        }
        string mergedPath;
        if (refPath.StartsWith('/'))
        {
            mergedPath = RemoveDotSegments(refPath);
        }
        else
        {
            string basePath = baseParsed.Path;
            string directory;
            if (baseParsed.HasAuthority && basePath.Length == 0) directory = "/";
            else
            {
                var slash = basePath.LastIndexOf('/');
                directory = slash >= 0 ? basePath[..(slash + 1)] : "";
            }
            mergedPath = RemoveDotSegments(directory + refPath);
        }
        var query = refQuery ?? baseParsed.Query;
        var result = baseParsed with
        {
            HasAuthority = baseParsed.HasAuthority,
            Authority = baseParsed.Authority,
            Path = mergedPath,
            Query = query,
            Fragment = refFragment,
        };
        return Compose(result, true);
    }

    private static bool TryAbsolute(string uri, out Parsed parsed)
    {
        parsed = null!;
        if (uri.Length == 0) return false;
        var colon = uri.IndexOf(':');
        if (colon <= 0) return false;
        var scheme = uri[..colon];
        if (!char.IsAsciiLetter(scheme[0])) return false;
        for (var i = 1; i < scheme.Length; i++)
        {
            var c = scheme[i];
            if (!char.IsAsciiLetterOrDigit(c) && c != '+' && c != '-' && c != '.') return false;
        }
        scheme = scheme.ToLowerInvariant();
        var rest = uri[(colon + 1)..];
        string? fragment = null;
        var hash = rest.IndexOf('#');
        if (hash >= 0)
        {
            fragment = rest[(hash + 1)..];
            rest = rest[..hash];
        }
        string? query = null;
        var q = rest.IndexOf('?');
        if (q >= 0)
        {
            query = rest[(q + 1)..];
            rest = rest[..q];
        }
        bool hasAuthority = rest.StartsWith("//");
        string authority = "";
        string path;
        if (hasAuthority)
        {
            rest = rest[2..];
            var slash = rest.IndexOf('/');
            if (slash < 0)
            {
                authority = rest;
                path = "";
            }
            else
            {
                authority = rest[..slash];
                path = rest[slash..];
            }
        }
        else
        {
            path = rest;
        }
        parsed = new Parsed(scheme, hasAuthority, authority, path, query, fragment);
        return true;
    }

    private static bool IsSpecialScheme(string scheme) =>
        scheme is "http" or "https" or "ws" or "wss" or "ftp" or "file";

    private static string Compose(Parsed parsed, bool normalize)
    {
        var scheme = parsed.Scheme.ToLowerInvariant();
        var path = parsed.Path;
        if (parsed.HasAuthority && IsSpecialScheme(scheme) && path.Length == 0) path = "/";
        if (normalize && path.Length > 0 && (parsed.HasAuthority || IsSpecialScheme(scheme)))
            path = RemoveDotSegments(path);
        var sb = new StringBuilder();
        sb.Append(scheme).Append(':');
        if (parsed.HasAuthority)
        {
            sb.Append("//").Append(NormalizeAuthority(scheme, parsed.Authority));
        }
        sb.Append(path);
        if (parsed.Query is not null) sb.Append('?').Append(parsed.Query);
        if (parsed.Fragment is not null) sb.Append('#').Append(parsed.Fragment);
        return sb.ToString();
    }

    private static string NormalizeAuthority(string scheme, string authority)
    {
        if (authority.Length == 0) return authority;
        var at = authority.LastIndexOf('@');
        var userInfo = at >= 0 ? authority[..(at + 1)] : "";
        var hostPort = at >= 0 ? authority[(at + 1)..] : authority;
        // Split host and port, preserving bracketed IPv6.
        string host = hostPort;
        string port = "";
        if (hostPort.StartsWith('['))
        {
            var close = hostPort.IndexOf(']');
            if (close >= 0)
            {
                host = hostPort[..(close + 1)];
                port = hostPort[(close + 1)..];
            }
        }
        else
        {
            var p = hostPort.LastIndexOf(':');
            if (p >= 0)
            {
                host = hostPort[..p];
                port = hostPort[p..];
            }
        }
        host = host.ToLowerInvariant();
        // Remove default ports as WHATWG URL does.
        if ((scheme == "http" && port == ":80") ||
            (scheme == "https" && port == ":443") ||
            (scheme == "ws" && port == ":80") ||
            (scheme == "wss" && port == ":443") ||
            (scheme == "ftp" && port == ":21"))
            port = "";
        return userInfo + host + port;
    }

    private static string RemoveDotSegments(string path)
    {
        if (path.Length == 0) return path;
        var leadingSlash = path.StartsWith('/');
        var trailingSlash = path.EndsWith('/');
        var segments = path.Split('/');
        var stack = new List<string>();
        var start = leadingSlash ? 1 : 0;
        for (var i = start; i < segments.Length; i++)
        {
            var segment = segments[i];
            if (segment == ".")
            {
                if (i == segments.Length - 1) trailingSlash = true;
                continue;
            }
            if (segment == "..")
            {
                if (stack.Count > 0) stack.RemoveAt(stack.Count - 1);
                if (i == segments.Length - 1) trailingSlash = true;
                continue;
            }
            if (i == segments.Length - 1 && segment.Length == 0)
            {
                trailingSlash = true;
                continue;
            }
            if (i == start && segment.Length == 0)
            {
                continue;
            }
            stack.Add(segment);
        }
        var result = string.Join('/', stack);
        if (leadingSlash) result = "/" + result;
        if (trailingSlash && !result.EndsWith('/')) result += "/";
        if (result.Length == 0 && leadingSlash) result = "/";
        return result;
    }

    public static string DecodeUriComponent(string value)
    {
        // Match decodeURIComponent for valid UTF-8 percent escapes; throw on malformed sequences.
        var bytes = new List<byte>();
        var sb = new StringBuilder();
        void Flush()
        {
            if (bytes.Count == 0) return;
            sb.Append(Encoding.UTF8.GetString(bytes.ToArray()));
            bytes.Clear();
        }
        for (var i = 0; i < value.Length; i++)
        {
            if (value[i] == '%')
            {
                if (i + 2 >= value.Length || !byte.TryParse(value.AsSpan(i + 1, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var b))
                    throw new UriFormatException("URI malformed");
                bytes.Add(b);
                i += 2;
            }
            else
            {
                Flush();
                sb.Append(value[i]);
            }
        }
        Flush();
        return sb.ToString();
    }
}

internal sealed class SchemaResolver
{
    public string Draft { get; }
    public string RootBase => SchemaUri.DefaultBase;
    public Dictionary<object, string> BaseOf { get; } = new(ReferenceEqualityComparer.Instance);
    public Dictionary<string, Dictionary<string, object?>> DynamicAnchors { get; } = new(StringComparer.Ordinal);

    private readonly object? _root;
    private readonly SchemaCompileOptions _options;
    private readonly Dictionary<string, object?> _registry = new(StringComparer.Ordinal);
    private readonly Dictionary<string, object?> _resources = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Dictionary<string, object?>> _anchors = new(StringComparer.Ordinal);
    private readonly HashSet<string> _unresolved = new(StringComparer.Ordinal);
    private bool _indexed;
    private readonly bool _rejectUnresolved;

    private static readonly string[] SchemaKeywords =
    [
        "additionalProperties", "propertyNames", "contains", "not", "if", "then", "else",
        "unevaluatedProperties", "unevaluatedItems", "additionalItems", "contentSchema", "items",
    ];

    private static readonly string[] MapKeywords =
    [
        "properties", "patternProperties", "$defs", "definitions", "dependentSchemas", "dependencies",
    ];

    private static readonly string[] ArrayKeywords =
    [
        "allOf", "anyOf", "oneOf", "prefixItems", "items",
    ];

    public SchemaResolver(object? root, SchemaCompileOptions options)
    {
        Draft = options.Draft == "7" ? "7" : "2020-12";
        _root = root;
        _options = options;
        _rejectUnresolved = options.UnresolvedRefs == "reject";
    }

    public string BaseFor(Dictionary<string, object?> node, string baseUri)
    {
        if (BaseOf.TryGetValue(node, out var indexed)) return indexed;
        if (!SchemaValue.GetKeyword(node, "$id", out var idNode) || idNode is not string id)
            return baseUri;
        if (!_indexed)
        {
            EnsureIndexed();
            if (BaseOf.TryGetValue(node, out indexed)) return indexed;
        }
        if (Draft == "7" && (HasRef(node) || id.StartsWith('#'))) return baseUri;
        return SchemaUri.DocumentOf(SchemaUri.ResolveUri(id, baseUri));
    }

    private static bool HasRef(Dictionary<string, object?> node) =>
        SchemaValue.GetKeyword(node, "$ref", out var r) && r is string;

    public void EnsureIndexed()
    {
        if (_indexed) return;
        _indexed = true;
        if (_options.Schemas is not null)
        {
            foreach (var (uri, schema) in _options.Schemas)
            {
                var normalized = SchemaValue.Normalize(schema);
                _registry[SchemaUri.DocumentOf(SchemaUri.ResolveUri(uri, SchemaUri.DefaultBase))] = normalized;
            }
        }
        _resources[SchemaUri.DefaultBase] = _root;
        Index(_root, SchemaUri.DefaultBase);
    }

    public (object? Node, string Base) Resolve(string reference, string baseUri)
    {
        EnsureIndexed();
        if (!_rejectUnresolved) return Find(reference, baseUri);
        try
        {
            return Find(reference, baseUri);
        }
        catch
        {
            _unresolved.Add(SchemaUri.ResolveUri(reference, baseUri));
            return (false, baseUri);
        }
    }

    public bool IsUnresolved(string reference, string baseUri) =>
        _unresolved.Contains(SchemaUri.ResolveUri(reference, baseUri));

    private (object? Node, string Base) Find(string reference, string baseUri)
    {
        var uri = SchemaUri.ResolveUri(reference, baseUri);
        var doc = SchemaUri.DocumentOf(uri);
        var fragment = uri.Length > doc.Length ? SchemaUri.DecodeUriComponent(uri[(doc.Length + 1)..]) : "";
        object? root;
        if (_resources.TryGetValue(doc, out var existing)) root = existing;
        else root = Load(doc);
        if (root is null)
            throw new InvalidOperationException($"Unresolved $ref {reference} (no schema registered for {doc})");
        if (fragment.Length == 0) return (root, doc);
        if (fragment.StartsWith('/')) return Pointer(root, doc, fragment);
        if (_anchors.TryGetValue($"{doc}#{fragment}", out var target))
            return (target, BaseOf.TryGetValue(target, out var b) ? b : doc);
        throw new InvalidOperationException($"Unresolved $ref {reference} (no anchor {fragment} in {doc})");
    }

    public bool IsResource(object? node, string baseUri)
    {
        EnsureIndexed();
        return node is not null && _resources.TryGetValue(baseUri, out var resource) && ReferenceEquals(resource, node);
    }

    private object? Load(string doc)
    {
        if (!_registry.TryGetValue(doc, out var schema)) return null;
        _resources[doc] = schema;
        Index(schema, doc);
        return schema;
    }

    private void Index(object? node, string baseUri)
    {
        if (node is not Dictionary<string, object?> obj) return;
        if (BaseOf.ContainsKey(obj)) return;
        var b = baseUri;
        var refOnly = Draft == "7" && SchemaValue.GetKeyword(obj, "$ref", out var refNode) && refNode is string;
        if (!refOnly && SchemaValue.GetKeyword(obj, "$id", out var idNode) && idNode is string id)
        {
            if (Draft == "7" && id.StartsWith('#'))
            {
                _anchors[SchemaUri.DocumentOf(b) + id] = obj;
            }
            else
            {
                var uri = SchemaUri.ResolveUri(id, b);
                b = SchemaUri.DocumentOf(uri);
                _resources[b] = obj;
                if (uri.Length > b.Length + 1) _anchors[uri] = obj;
            }
        }
        BaseOf[obj] = b;
        if (refOnly) return;
        if (Draft != "7")
        {
            if (SchemaValue.GetKeyword(obj, "$anchor", out var anchorNode) && anchorNode is string anchor)
                _anchors[$"{b}#{anchor}"] = obj;
            if (SchemaValue.GetKeyword(obj, "$dynamicAnchor", out var dynamicAnchorNode) && dynamicAnchorNode is string dynamicAnchor)
            {
                _anchors[$"{b}#{dynamicAnchor}"] = obj;
                DynamicAnchors[$"{b}#{dynamicAnchor}"] = obj;
            }
        }
        foreach (var key in SchemaKeywords)
        {
            if (obj.TryGetValue(key, out var child) && SchemaValue.IsSchemaObject(child))
                Index(child, b);
            else if (key == "items" && child is List<object?> itemList)
                foreach (var item in itemList) Index(item, b);
        }
        foreach (var key in MapKeywords)
        {
            if (obj.TryGetValue(key, out var mapNode) && mapNode is Dictionary<string, object?> map)
                foreach (var (_, value) in map) Index(value, b);
        }
        foreach (var key in ArrayKeywords)
        {
            if (key == "items") continue;
            if (obj.TryGetValue(key, out var listNode) && listNode is List<object?> list)
                foreach (var item in list) Index(item, b);
        }
    }

    private (object? Node, string Base) Pointer(object? root, string baseUri, string fragment)
    {
        object? node = root;
        var b = baseUri;
        foreach (var raw in fragment.Split('/').Skip(1))
        {
            var key = raw.Replace("~1", "/").Replace("~0", "~");
            var found = false;
            object? next = null;
            if (node is Dictionary<string, object?> obj)
            {
                if (obj.TryGetValue(key, out next)) found = true;
            }
            else if (node is List<object?> list)
            {
                if (int.TryParse(key, NumberStyles.None, CultureInfo.InvariantCulture, out var index) &&
                    index >= 0 && index < list.Count)
                {
                    next = list[index];
                    found = true;
                }
            }
            if (!found) throw new InvalidOperationException($"Unresolved $ref #{fragment} in {baseUri}");
            node = next;
            if (node is Dictionary<string, object?> childObj && BaseOf.TryGetValue(childObj, out var indexed))
                b = indexed;
        }
        return (node, b);
    }
}
