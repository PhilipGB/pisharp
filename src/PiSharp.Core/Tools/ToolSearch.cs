using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using PiSharp.Core.Json;
using PiSharp.Core.Mcp;
using PiSharp.Core.Session;

namespace PiSharp.Core.Tools;

public sealed record ToolSearchDocument(string Name, string Text, string? NamespaceText = null);

public sealed class ToolSearchNamespace
{
    public required string Name { get; init; }
    public string? Description { get; init; }
    public string? Instructions { get; init; }
    public IReadOnlyList<string>? Aliases { get; init; }
    public bool Pending { get; init; }
}

public sealed class ToolSearchCatalogTool
{
    public required string Name { get; init; }
    public string? Description { get; init; }
    public JsonNode? InputSchema { get; init; }
    public JsonNode? OutputSchema { get; init; }
    public string? Namespace { get; init; }
}

public sealed class ToolSearchCatalog
{
    public List<ToolSearchCatalogTool> Tools { get; init; } = new();
    public List<ToolSearchNamespace> Namespaces { get; init; } = new();
}

public sealed class ToolSearchToolInfo
{
    public required string Name { get; init; }
    public required string Description { get; init; }
    public JsonObject Parameters { get; init; } = new();
    public JsonNode? OutputSchema { get; init; }
    public string Exposure { get; init; } = "direct";
    public ToolSearchNamespace? Namespace { get; init; }
}

public interface IToolSearchEnvironment
{
    IReadOnlyList<string> GetActiveTools();
    IReadOnlyList<ToolSearchToolInfo> GetAllTools();
    void SetActiveTools(IReadOnlyList<string> names);
}

public sealed class InMemoryToolSearchEnvironment : IToolSearchEnvironment
{
    private List<string> _active;
    private readonly List<ToolSearchToolInfo> _tools;
    public InMemoryToolSearchEnvironment(IEnumerable<ToolSearchToolInfo> tools, IEnumerable<string>? active = null)
    {
        _tools = tools.ToList();
        _active = active?.ToList() ?? new List<string>();
    }
    public IReadOnlyList<string> GetActiveTools() => _active.ToList();
    public IReadOnlyList<ToolSearchToolInfo> GetAllTools() => _tools.ToList();
    public void SetActiveTools(IReadOnlyList<string> names) => _active = names.ToList();
}

public static class ToolSearchRanking
{
    private const double K1 = 1.2;
    private const double B = 0.75;
    private const double NameWeight = 3;
    private const double NamespaceWeight = 0.5;

    private static readonly Regex CamelLowerUpper = new("([a-z0-9])([A-Z])", RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex CamelUpperLower = new("([A-Z]+)([A-Z][a-z])", RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex NonWordAscii = new("^[a-z0-9 ]*$", RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex AsciiAlnum = new("^[a-z0-9]+$", RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex SpecialPlural = new("(ches|shes|sses|xes|zes)$", RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex NameInvalid = new("[^a-z0-9_$]", RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly HashSet<string> StopWords = new(StringComparer.Ordinal)
    {
        "a", "an", "and", "are", "as", "at", "be", "by", "for", "from", "in", "is", "it",
        "of", "on", "or", "that", "the", "this", "to", "with",
    };

    public static List<string> Tokenize(string text)
    {
        var normalized = text.Normalize(NormalizationForm.FormC);
        normalized = CamelLowerUpper.Replace(normalized, "$1 $2");
        normalized = CamelUpperLower.Replace(normalized, "$1 $2");
        normalized = normalized.ToLowerInvariant();
        var wordsText = new StringBuilder(normalized.Length);
        var lastSeparator = false;
        foreach (var rune in normalized.EnumerateRunes())
        {
            var category = CharUnicodeInfo.GetUnicodeCategory(rune.Value);
            var keep = category is
                UnicodeCategory.UppercaseLetter or UnicodeCategory.LowercaseLetter or
                UnicodeCategory.TitlecaseLetter or UnicodeCategory.ModifierLetter or UnicodeCategory.OtherLetter or
                UnicodeCategory.NonSpacingMark or UnicodeCategory.SpacingCombiningMark or UnicodeCategory.EnclosingMark or
                UnicodeCategory.DecimalDigitNumber or UnicodeCategory.LetterNumber or UnicodeCategory.OtherNumber;
            if (keep)
            {
                wordsText.Append(rune.ToString());
                lastSeparator = false;
            }
            else if (!lastSeparator)
            {
                wordsText.Append(' ');
                lastSeparator = true;
            }
        }
        var cleaned = wordsText.ToString();
        IEnumerable<string> words;
        if (NonWordAscii.IsMatch(cleaned))
            words = cleaned.Split(' ');
        else
            words = UnicodeWordSegmenter.Segment(cleaned);
        var result = new List<string>();
        foreach (var word in words)
        {
            if (word.Length == 0 || StopWords.Contains(word)) continue;
            result.Add(AsciiAlnum.IsMatch(word) ? Stem(word) : word);
        }
        return result;
    }

    private static string Stem(string term)
    {
        if (term.Length > 4 && term.EndsWith("ies", StringComparison.Ordinal))
            return term[..^3] + "y";
        if (term.Length > 4 && SpecialPlural.IsMatch(term))
            return term[..^2];
        if (term.Length > 3 && term.EndsWith('s') && !term.EndsWith("ss", StringComparison.Ordinal))
            return term[..^1];
        return term;
    }

    private static string NormalizeName(string name) =>
        NameInvalid.Replace(name.Trim().ToLowerInvariant(), "_");

    private static bool IsExactNameQuery(string query, string name)
    {
        var normalized = NormalizeName(name);
        return normalized == query || normalized.EndsWith("__" + query, StringComparison.Ordinal);
    }

    private sealed class IndexedDocument
    {
        public required string Name { get; init; }
        public required HashSet<string> NameTerms { get; init; }
        public required HashSet<string> LocalNameTerms { get; init; }
        public required Dictionary<string, int> TextCounts { get; init; }
        public required int TextLength { get; init; }
        public required HashSet<string> NamespaceTerms { get; init; }
    }

    public static List<string> RankDocuments(string query, IReadOnlyList<ToolSearchDocument> documents, int limit)
    {
        var queryTerms = new List<string>();
        var querySet = new HashSet<string>(StringComparer.Ordinal);
        foreach (var term in Tokenize(query))
            if (querySet.Add(term)) queryTerms.Add(term);
        if (queryTerms.Count == 0 || documents.Count == 0 || limit <= 0) return new List<string>();
        var indexed = documents.Select(IndexDocument).ToList();
        var averageLength = indexed.Sum(d => (double)d.TextLength) / indexed.Count;
        if (averageLength == 0 || double.IsNaN(averageLength)) averageLength = 1;
        var idf = new Dictionary<string, double>(StringComparer.Ordinal);
        foreach (var term in queryTerms)
        {
            var frequency = indexed.Count(d => d.NameTerms.Contains(term) || d.TextCounts.ContainsKey(term) || d.NamespaceTerms.Contains(term));
            idf[term] = Math.Log(1 + (indexed.Count - frequency + 0.5) / (frequency + 0.5));
        }
        var fullNameBonus = idf.Values.Sum();
        var exactQuery = NormalizeName(query);
        var matches = new List<(string Name, double Score, int Covered, bool Exact)>();
        foreach (var document in indexed)
        {
            var norm = K1 * (1 - B + (B * document.TextLength) / averageLength);
            double score = 0;
            var covered = 0;
            foreach (var term in queryTerms)
            {
                var count = document.TextCounts.TryGetValue(term, out var c) ? c : 0;
                var weight = (document.NameTerms.Contains(term) ? NameWeight : 0) +
                    (document.NamespaceTerms.Contains(term) ? NamespaceWeight : 0) +
                    (count * (K1 + 1)) / (count + norm);
                if (weight > 0) covered++;
                score += idf[term] * weight;
            }
            if (score == 0) continue;
            if (document.LocalNameTerms.Count > 0 && document.LocalNameTerms.All(querySet.Contains))
                score += fullNameBonus;
            matches.Add((document.Name, score, covered, IsExactNameQuery(exactQuery, document.Name)));
        }
        return matches
            .OrderByDescending(m => m.Exact)
            .ThenByDescending(m => m.Covered)
            .ThenByDescending(m => m.Score)
            .Take(limit)
            .Select(m => m.Name)
            .ToList();
    }

    private static IndexedDocument IndexDocument(ToolSearchDocument document)
    {
        var textCounts = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var term in Tokenize(document.Text))
            textCounts[term] = textCounts.GetValueOrDefault(term) + 1;
        var segments = document.Name.Split("__");
        var localTerms = Tokenize(segments[^1]).Distinct(StringComparer.Ordinal).ToHashSet(StringComparer.Ordinal);
        return new IndexedDocument
        {
            Name = document.Name,
            NameTerms = Tokenize(document.Name).ToHashSet(StringComparer.Ordinal),
            LocalNameTerms = localTerms,
            TextCounts = textCounts,
            TextLength = textCounts.Values.Sum(),
            NamespaceTerms = Tokenize(document.NamespaceText ?? "").ToHashSet(StringComparer.Ordinal),
        };
    }

    public static string ToolSearchText(string? description, JsonNode? inputSchema)
    {
        var parts = new List<string> { description ?? "" };
        var seen = new HashSet<JsonObject>(ReferenceEqualityComparer.Instance);
        if (inputSchema is JsonObject root) seen.Add(root);
        SchemaText(inputSchema, inputSchema, parts, seen);
        return string.Join(" ", parts.Where(part => part.Trim().Length > 0));
    }

    private static void SchemaText(JsonNode? schema, JsonNode? root, List<string> parts, HashSet<JsonObject> seen)
    {
        if (schema is not JsonObject obj) return;
        if (PiJson.Str(obj, "$ref") is { } reference)
        {
            var target = ResolveSchemaRef(reference, root);
            if (target is JsonObject targetObj && seen.Add(targetObj))
                SchemaText(targetObj, root, parts, seen);
        }
        if (obj.TryGetPropertyValue("description", out var descriptionNode) &&
            descriptionNode is JsonValue descriptionValue &&
            descriptionValue.TryGetValue<string>(out var description))
            parts.Add(description);
        if (obj.TryGetPropertyValue("properties", out var propertiesNode) && propertiesNode is JsonObject properties)
        {
            foreach (var (name, property) in properties)
            {
                parts.Add(name);
                SchemaText(property, root, parts, seen);
            }
        }
        SchemaText(obj.TryGetPropertyValue("items", out var itemsNode) ? itemsNode : null, root, parts, seen);
        foreach (var key in new[] { "anyOf", "oneOf", "allOf" })
        {
            if (obj.TryGetPropertyValue(key, out var variantsNode) && variantsNode is JsonArray variants)
                foreach (var variant in variants) SchemaText(variant, root, parts, seen);
        }
    }

    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    private static string DecodeUriComponent(string value)
    {
        var bytes = new List<byte>();
        var sb = new StringBuilder();
        void Flush()
        {
            if (bytes.Count == 0) return;
            sb.Append(StrictUtf8.GetString(bytes.ToArray()));
            bytes.Clear();
        }
        for (var i = 0; i < value.Length; i++)
        {
            if (value[i] == '%')
            {
                if (i + 2 >= value.Length ||
                    !byte.TryParse(value.AsSpan(i + 1, 2), System.Globalization.NumberStyles.HexNumber,
                        System.Globalization.CultureInfo.InvariantCulture, out var b))
                    throw new FormatException("URI malformed");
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

    public static JsonNode? ResolveSchemaRef(string reference, JsonNode? root)
    {
        if (reference != "#" && !reference.StartsWith("#/", StringComparison.Ordinal)) return null;
        JsonNode? current = root;
        if (reference.Length > 2)
        {
            foreach (var segment in reference[2..].Split('/').Where(segment => segment.Length > 0))
            {
                string decoded;
                try { decoded = DecodeUriComponent(segment); }
                catch { return null; }
                var key = decoded.Replace("~1", "/").Replace("~0", "~");
                if (current is not JsonObject obj || !obj.TryGetPropertyValue(key, out var next)) return null;
                current = next;
            }
        }
        if (current is JsonValue boolValue && boolValue.TryGetValue<bool>(out _)) return current;
        return current is JsonObject ? current : null;
    }

    public static List<ToolSearchCatalogTool> SearchCatalog(
        ToolSearchCatalog catalog, string query, int limit, IReadOnlyList<ToolSearchNamespace>? within = null)
    {
        var namespaces = new Dictionary<string, ToolSearchNamespace>(StringComparer.Ordinal);
        foreach (var ns in catalog.Namespaces) namespaces[ns.Name] = ns;
        var pool = within is null
            ? catalog.Tools
            : catalog.Tools.Where(tool => within.Any(ns => ns.Name == tool.Namespace)).ToList();
        var documents = new List<ToolSearchDocument>();
        foreach (var tool in pool)
        {
            string? namespaceText = null;
            if (within is null && tool.Namespace is not null && namespaces.TryGetValue(tool.Namespace, out var ns))
                namespaceText = $"{ns.Name} {ns.Description ?? ""} {ns.Instructions ?? ""}";
            documents.Add(new ToolSearchDocument(tool.Name, ToolSearchText(tool.Description, tool.InputSchema), namespaceText));
        }
        return RankDocuments(query, documents, limit)
            .Select(name => pool.First(tool => tool.Name == name))
            .ToList();
    }
}

internal static class UnicodeWordSegmenter
{
    private static readonly Lazy<Segmenter?> Loaded = new(LoadSegmenter);

    public static List<string> Segment(string text)
    {
        if (Loaded.Value is { } segmenter)
        {
            try { return segmenter(text); }
            catch { }
        }
        return Fallback(text);
    }

    private static List<string> Fallback(string text)
    {
        var result = new List<string>();
        foreach (var part in text.Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            var runes = part.EnumerateRunes().ToList();
            var i = 0;
            while (i < runes.Count)
            {
                var cp = runes[i].Value;
                var isLatin = cp < 0x2E80 || (cp >= 0xFB00 && cp < 0xFF00);
                if (isLatin)
                {
                    var start = i;
                    while (i < runes.Count)
                    {
                        var c = runes[i].Value;
                        if (!(c < 0x2E80 || (c >= 0xFB00 && c < 0xFF00))) break;
                        i++;
                    }
                    result.Add(string.Concat(runes.GetRange(start, i - start).Select(r => r.ToString())));
                }
                else
                {
                    var start = i;
                    var hiragana = cp >= 0x3040 && cp <= 0x309F;
                    while (i < runes.Count)
                    {
                        var c = runes[i].Value;
                        if (c < 0x2E80 || (c >= 0xFB00 && c < 0xFF00)) break;
                        var isHira = c >= 0x3040 && c <= 0x309F;
                        if (isHira != hiragana) break;
                        i++;
                    }
                    var chunk = runes.GetRange(start, i - start);
                    if (!hiragana && chunk.Count > 2)
                    {
                        for (var j = 0; j < chunk.Count; j += 2)
                            result.Add(string.Concat(chunk.Skip(j).Take(2).Select(r => r.ToString())));
                    }
                    else
                    {
                        result.Add(string.Concat(chunk.Select(r => r.ToString())));
                    }
                }
            }
        }
        return result;
    }

    private static Segmenter? LoadSegmenter()
    {
        foreach (var libraryName in CandidateLibraryNames())
        {
            if (!NativeLibrary.TryLoad(libraryName, typeof(UnicodeWordSegmenter).Assembly, null, out var handle)) continue;
            foreach (var suffix in CandidateSuffixes())
            {
                if (!NativeLibrary.TryGetExport(handle, "ubrk_open" + suffix, out var openPtr)) continue;
                if (!NativeLibrary.TryGetExport(handle, "ubrk_first" + suffix, out var firstPtr) ||
                    !NativeLibrary.TryGetExport(handle, "ubrk_next" + suffix, out var nextPtr) ||
                    !NativeLibrary.TryGetExport(handle, "ubrk_getRuleStatus" + suffix, out var statusPtr) ||
                    !NativeLibrary.TryGetExport(handle, "ubrk_close" + suffix, out var closePtr))
                    continue;
                try
                {
                    var open = Marshal.GetDelegateForFunctionPointer<UbrkOpen>(openPtr);
                    var first = Marshal.GetDelegateForFunctionPointer<UbrkFirst>(firstPtr);
                    var next = Marshal.GetDelegateForFunctionPointer<UbrkNext>(nextPtr);
                    var status = Marshal.GetDelegateForFunctionPointer<UbrkGetRuleStatus>(statusPtr);
                    var close = Marshal.GetDelegateForFunctionPointer<UbrkClose>(closePtr);
                    return text => SegmentWithIcu(open, first, next, status, close, text);
                }
                catch
                {
                    // Try another candidate.
                }
            }
        }
        return null;
    }

    private static IEnumerable<string> CandidateLibraryNames()
    {
        yield return "libicuuc.so";
        for (var version = 100; version >= 50; version--)
            yield return $"libicuuc.so.{version}";
        for (var version = 100; version >= 50; version--)
            yield return $"libicuuc.{version}.dylib";
        yield return "libicuuc.dylib";
        yield return "libicucore.dylib";
        yield return "icuuc.dll";
        for (var version = 100; version >= 50; version--)
            yield return $"icuuc{version}.dll";
    }

    private static IEnumerable<string> CandidateSuffixes()
    {
        for (var version = 100; version >= 50; version--)
            yield return $"_{version}";
        yield return "";
    }

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate IntPtr UbrkOpen(int type, IntPtr locale, IntPtr text, int textLength, out int status);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int UbrkFirst(IntPtr bi);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int UbrkNext(IntPtr bi);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int UbrkGetRuleStatus(IntPtr bi);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void UbrkClose(IntPtr bi);

    private delegate List<string> Segmenter(string text);

    private static List<string> SegmentWithIcu(
        UbrkOpen open, UbrkFirst first, UbrkNext next, UbrkGetRuleStatus getStatus, UbrkClose close, string text)
    {
        var result = new List<string>();
        if (text.Length == 0) return result;
        var buffer = Marshal.StringToHGlobalUni(text);
        var iterator = IntPtr.Zero;
        try
        {
            iterator = open(1, IntPtr.Zero, buffer, text.Length, out var error);
            if (iterator == IntPtr.Zero || error > 0) return Fallback(text);
            var start = first(iterator);
            while (true)
            {
                var end = next(iterator);
                if (end < 0) break;
                if (getStatus(iterator) > 0) result.Add(text[start..end]);
                start = end;
            }
            return result;
        }
        finally
        {
            if (iterator != IntPtr.Zero) close(iterator);
            Marshal.FreeHGlobal(buffer);
        }
    }
}

public static class ToolSearchConstants
{
    public const string ToolName = "tool_search";
    public const int DefaultLimit = 8;
    public const string PromptSnippet = "Search for tools that are not loaded yet and load the matches";
    public const string Description =
        "# Tool discovery\n\nSearches over deferred tool metadata with BM25 and exposes matching tools for the next model call.\n\nSome of the tools, such as tools of MCP servers, may not have been provided to you upfront, and you should use this tool (`tool_search`) to search for the required tools. For MCP tool discovery, always use `tool_search`.";
}

public sealed class ToolSearchTool : ITool
{
    private readonly IToolSearchEnvironment? _tools;

    public ToolSearchTool(IToolSearchEnvironment? tools = null)
    {
        _tools = tools;
    }

    public string Name => ToolSearchConstants.ToolName;
    public string? Label => ToolSearchConstants.ToolName;
    public string? PromptSnippet => ToolSearchConstants.PromptSnippet;
    public IReadOnlyList<string> PromptGuidelines => Array.Empty<string>();
    public string Exposure => "model-only";
    public bool DefaultActive => false;
    public string ReachesTools => "all";

    public JsonObject Declaration => new()
    {
        ["name"] = Name,
        ["description"] = ToolSearchConstants.Description,
        ["parameters"] = new JsonObject
        {
            ["type"] = "object",
            ["required"] = new JsonArray("query"),
            ["properties"] = new JsonObject
            {
                ["query"] = new JsonObject
                {
                    ["type"] = "string",
                    ["description"] = "Search query for deferred tools.",
                },
                ["limit"] = new JsonObject
                {
                    ["type"] = "number",
                    ["description"] = "Maximum number of tools to return. Defaults to 8.",
                },
            },
        },
    };

    public Task<ToolResult> ExecuteAsync(
        string toolCallId, JsonObject args, ToolContext ctx, Func<JsonObject, Task>? onUpdate, CancellationToken ct)
    {
        var query = PiJson.Str(args, "query")
            ?? throw new InvalidOperationException("Cannot read properties of undefined (reading 'trim')");
        if (query.Trim().Length == 0)
            throw new InvalidOperationException("query must not be empty");
        var max = ToolSearchConstants.DefaultLimit;
        if (args.TryGetPropertyValue("limit", out var limitNode) && limitNode is not null)
        {
            double? limitValue = null;
            if (limitNode is JsonValue limitJson)
            {
                if (limitJson.TryGetValue<double>(out var numberDouble)) limitValue = numberDouble;
                else if (limitJson.TryGetValue<long>(out var numberLong)) limitValue = numberLong;
                else if (limitJson.TryGetValue<int>(out var numberInt)) limitValue = numberInt;
                else if (limitJson.TryGetValue<JsonElement>(out var element) && element.ValueKind == JsonValueKind.Number)
                    limitValue = element.GetDouble();
            }
            if (limitValue is null || !double.IsFinite(limitValue.Value) ||
                Math.Floor(limitValue.Value) != limitValue.Value || limitValue.Value <= 0)
                throw new InvalidOperationException("limit must be a positive integer");
            max = (int)Math.Min(limitValue.Value, int.MaxValue);
        }
        var results = new List<(string Name, string Description)>();
        if (_tools is not null)
        {
            var active = _tools.GetActiveTools().ToList();
            var all = _tools.GetAllTools();
            var candidates = all.Where(tool =>
                    (tool.Exposure is "codemode" or "deferred") &&
                    !active.Contains(tool.Name) &&
                    McpInputSchema.IsDeclarable(tool.Parameters))
                .ToList();
            var catalog = new ToolSearchCatalog
            {
                Tools = candidates.Select(tool => new ToolSearchCatalogTool
                {
                    Name = tool.Name,
                    Description = tool.Description,
                    InputSchema = tool.Parameters,
                    Namespace = tool.Namespace?.Name,
                }).ToList(),
                Namespaces = candidates.Where(tool => tool.Namespace is not null)
                    .Select(tool => tool.Namespace!).ToList(),
            };
            var matchedNames = ToolSearchRanking.SearchCatalog(catalog, query, max).Select(tool => tool.Name).ToList();
            if (matchedNames.Count > 0)
                _tools.SetActiveTools(active.Concat(matchedNames).ToList());
            foreach (var name in matchedNames)
                results.Add((name, candidates.FirstOrDefault(tool => tool.Name == name)?.Description ?? ""));
        }
        var text = results.Count == 0
            ? "No matching tools found."
            : $"Loaded {results.Count} tool{(results.Count == 1 ? "" : "s")}. They are available from your next call:\n" +
              string.Join("\n", results.Select(result => $"- {result.Name}: {FirstLine(result.Description)}"));
        var loaded = new JsonArray(results.Select(result => (JsonNode?)JsonValue.Create(result.Name)).ToArray());
        return Task.FromResult(new ToolResult
        {
            Content = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = text }),
            Details = new JsonObject { ["loaded"] = loaded },
        });
    }

    private static string FirstLine(string description)
    {
        var trimmed = description.Trim();
        var match = Regex.Match(trimmed, "^.*?(?=\\r?\\n|$)", RegexOptions.Singleline | RegexOptions.CultureInvariant);
        return match.Success ? match.Value : trimmed;
    }
}
