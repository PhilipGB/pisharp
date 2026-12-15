using System.Text.Json.Nodes;
using PiSharp.Core.Json;
using PiSharp.Core.Messages;
using PiSharp.Core.Paths;

namespace PiSharp.Core.Session;

public sealed class SessionInfo
{
    public required string Path { get; init; }
    public required string Id { get; init; }
    public required string Cwd { get; init; }
    public string? Name { get; init; }
    public string? ParentSessionPath { get; init; }
    public DateTime Created { get; init; }
    public DateTime Modified { get; init; }
    public int MessageCount { get; init; }
    public required string FirstMessage { get; init; }
    public required string AllMessagesText { get; init; }
}

public sealed class ProjectedSessionEntry
{
    public required JsonObject SourceEntry { get; init; }
    public required List<JsonObject> Messages { get; init; }
}

public sealed class SessionProjection
{
    public required List<ProjectedSessionEntry> Entries { get; init; }
    public required List<JsonObject> Messages { get; init; }
    public required string ThinkingLevel { get; init; }
    public (string Provider, string ModelId)? Model { get; init; }
}

/// <summary>Pi JSONL session tree with v1/v2/v3 migration and canonical context projection.</summary>
public sealed class SessionManager
{
    public const int CurrentSessionVersion = 3;

    private readonly string _cwd;
    private readonly string? _customSessionDir;
    private readonly string _sessionDir;
    private readonly bool _persist;
    private string _sessionId = "";
    private string? _sessionFile;
    private bool _flushed;
    private List<JsonObject> _fileEntries = new();
    private Dictionary<string, JsonObject> _byId = new();
    private Dictionary<string, string> _labelsById = new();
    private Dictionary<string, string> _labelTimestampsById = new();
    private string? _leafId;

    public string Cwd => _cwd;
    public string? SessionFile => _sessionFile;
    public bool IsPersisted => _persist;
    public string SessionDir => _sessionDir;
    public string SessionId => _sessionId;
    public string? LeafId => _leafId;
    public IReadOnlyList<JsonObject> Entries => _fileEntries.Where(e => PiJson.Str(e, "type") != "session").ToList();
    public JsonObject Header => _fileEntries[0];

    private SessionManager(string cwd, string? sessionDir, string? sessionFile, bool persist, string? id = null, string? parentSession = null, List<JsonObject>? preloaded = null)
    {
        _cwd = PiPaths.ResolvePath(cwd);
        var defaultDir = PiPaths.GetDefaultSessionDir(_cwd, PiPaths.GetAgentDir());
        _customSessionDir = sessionDir is not null && !PiPaths.PathsEqual(sessionDir, defaultDir) ? PiPaths.NormalizePath(sessionDir) : null;
        _sessionDir = persist ? (_customSessionDir ?? defaultDir) : "";
        _persist = persist;
        if (sessionFile is not null)
        {
            _sessionFile = PiPaths.ResolvePath(sessionFile);
            if (File.Exists(_sessionFile))
            {
                var entries = preloaded ?? LoadEntriesFromFile(_sessionFile);
                if (entries.Count == 0)
                {
                    if (new FileInfo(_sessionFile).Length > 0)
                        throw new InvalidOperationException($"Session file is not a valid pi session: {_sessionFile}");
                    NewSession(id, parentSession);
                    _sessionFile = PiPaths.ResolvePath(sessionFile);
                    RewriteFile();
                    _flushed = true;
                    return;
                }
                LoadEntries(entries, id, parentSession);
                _flushed = true;
            }
            else
            {
                NewSession(id, parentSession);
                _sessionFile = PiPaths.ResolvePath(sessionFile);
            }
        }
        else if (preloaded is { Count: > 0 })
        {
            LoadEntries(preloaded, id, parentSession);
        }
        else
        {
            NewSession(id, parentSession);
        }
    }

    public static SessionManager Create(string cwd, string? sessionDir = null, string? id = null, string? parentSession = null) =>
        new(cwd, sessionDir, null, true, id, parentSession);

    public static SessionManager Open(string path, string? sessionDir = null, string? cwdOverride = null)
    {
        var resolved = PiPaths.ResolvePath(path);
        string? cwd = cwdOverride;
        List<JsonObject>? entries = null;
        if (cwd == null && File.Exists(resolved))
        {
            entries = LoadEntriesFromFile(resolved);
            var header = entries.FirstOrDefault(e => PiJson.Str(e, "type") == "session");
            if (header is not null && PiJson.Str(header, "cwd") is { Length: > 0 } hcwd) cwd = hcwd;
        }
        return new SessionManager(cwd ?? Directory.GetCurrentDirectory(), sessionDir, resolved, true, preloaded: entries);
    }

    public static SessionManager InMemory(string? cwd = null, string? id = null, List<JsonObject>? entries = null) =>
        new(cwd ?? Directory.GetCurrentDirectory(), null, null, false, id, null, entries);

    public static SessionManager ContinueRecent(string cwd, string? sessionDir = null)
    {
        var dir = sessionDir is not null ? PiPaths.NormalizePath(sessionDir) : PiPaths.GetDefaultSessionDir(cwd, PiPaths.GetAgentDir());
        var filterCwd = sessionDir is not null && !PiPaths.PathsEqual(dir, PiPaths.GetDefaultSessionDir(cwd, PiPaths.GetAgentDir()));
        var recent = FindMostRecentSession(dir, filterCwd ? cwd : null);
        return recent is not null ? Open(recent, sessionDir) : Create(cwd, sessionDir);
    }

    public static SessionManager ForkFrom(string sourcePath, string targetCwd, string? sessionDir = null, string? id = null)
    {
        var resolvedSource = PiPaths.ResolvePath(sourcePath);
        var sourceEntries = LoadEntriesFromFile(resolvedSource);
        if (sourceEntries.Count == 0) throw new InvalidOperationException($"Cannot fork: source session file is empty or invalid: {resolvedSource}");
        var sourceHeader = sourceEntries.FirstOrDefault(e => PiJson.Str(e, "type") == "session")
            ?? throw new InvalidOperationException($"Cannot fork: source session has no header: {resolvedSource}");
        var resolvedCwd = PiPaths.ResolvePath(targetCwd);
        var dir = sessionDir is not null ? PiPaths.NormalizePath(sessionDir) : PiPaths.GetDefaultSessionDir(resolvedCwd, PiPaths.GetAgentDir());
        Directory.CreateDirectory(dir);
        if (id is not null) AssertValidSessionId(id);
        var newId = id ?? PiJson.UuidV7();
        var timestamp = DateTime.UtcNow;
        var iso = PiJson.TimestampIso(timestamp);
        var fileTimestamp = iso.Replace(':', '-').Replace('.', '-');
        var newFile = Path.Combine(dir, $"{fileTimestamp}_{newId}.jsonl");
        var header = new JsonObject
        {
            ["type"] = "session",
            ["version"] = CurrentSessionVersion,
            ["id"] = newId,
            ["timestamp"] = iso,
            ["cwd"] = resolvedCwd,
            ["parentSession"] = resolvedSource,
        };
        using (var writer = new StreamWriter(new FileStream(newFile, FileMode.CreateNew, FileAccess.Write, FileShare.Read), new System.Text.UTF8Encoding(false)))
        {
            writer.Write(PiJson.Stringify(header) + "\n");
            foreach (var entry in sourceEntries)
            {
                if (PiJson.Str(entry, "type") == "session") continue;
                writer.Write(PiJson.Stringify(entry) + "\n");
            }
        }
        return Open(newFile, sessionDir);
    }

    public static void AssertValidSessionId(string id)
    {
        if (string.IsNullOrEmpty(id) || !System.Text.RegularExpressions.Regex.IsMatch(id, @"^[A-Za-z0-9](?:[A-Za-z0-9._-]*[A-Za-z0-9])?$"))
            throw new InvalidOperationException("Session id must be non-empty, contain only alphanumeric characters, '-', '_', and '.', and start and end with an alphanumeric character");
    }

    private void NewSession(string? id = null, string? parentSession = null)
    {
        if (id is not null) AssertValidSessionId(id);
        _sessionId = id ?? PiJson.UuidV7();
        var timestamp = PiJson.TimestampIso();
        var header = new JsonObject
        {
            ["type"] = "session",
            ["version"] = CurrentSessionVersion,
            ["id"] = _sessionId,
            ["timestamp"] = timestamp,
            ["cwd"] = _cwd,
        };
        if (parentSession is not null) header["parentSession"] = parentSession;
        _fileEntries = [header];
        _byId.Clear();
        _labelsById.Clear();
        _labelTimestampsById.Clear();
        _leafId = null;
        _flushed = false;
        if (_persist)
        {
            var fileTimestamp = timestamp.Replace(':', '-').Replace('.', '-');
            _sessionFile = Path.Combine(_sessionDir, $"{fileTimestamp}_{_sessionId}.jsonl");
        }
    }

    private void LoadEntries(List<JsonObject> entries, string? forcedId = null, string? parentSession = null)
    {
        var header = entries.FirstOrDefault(e => PiJson.Str(e, "type") == "session");
        if (header is not null)
        {
            _fileEntries = entries;
            _sessionId = PiJson.Str(header, "id") ?? PiJson.UuidV7();
            if (MigrateToCurrentVersion(_fileEntries)) RewriteFile();
        }
        else
        {
            NewSession(forcedId, parentSession);
            _fileEntries.AddRange(entries);
        }
        BuildIndex();
    }

    private void BuildIndex()
    {
        _byId.Clear();
        _labelsById.Clear();
        _labelTimestampsById.Clear();
        _leafId = null;
        foreach (var entry in _fileEntries)
        {
            var type = PiJson.Str(entry, "type");
            if (type == "session") continue;
            var id = PiJson.Str(entry, "id");
            if (id is null) continue;
            _byId[id] = entry;
            _leafId = id;
            if (type == "label")
            {
                var target = PiJson.Str(entry, "targetId");
                var label = PiJson.Str(entry, "label");
                if (target is not null && !string.IsNullOrEmpty(label))
                {
                    _labelsById[target] = label;
                    _labelTimestampsById[target] = PiJson.Str(entry, "timestamp") ?? "";
                }
                else if (target is not null)
                {
                    _labelsById.Remove(target);
                    _labelTimestampsById.Remove(target);
                }
            }
        }
    }

    private void RewriteFile()
    {
        if (!_persist || _sessionFile is null) return;
        Directory.CreateDirectory(Path.GetDirectoryName(_sessionFile)!);
        using var writer = new StreamWriter(new FileStream(_sessionFile, FileMode.Create, FileAccess.Write, FileShare.Read), new System.Text.UTF8Encoding(false));
        foreach (var entry in _fileEntries) writer.Write(PiJson.Stringify(entry) + "\n");
    }

    private bool HasConversation() =>
        _fileEntries.Any(e => PiJson.Str(e, "type") == "message" &&
            PiJson.Obj(e, "message") is { } m && PiJson.Str(m, "role") is "user" or "assistant");

    private void Persist(JsonObject entry)
    {
        if (!_persist || _sessionFile is null) return;
        if (!_flushed)
        {
            if (!HasConversation()) return;
            Directory.CreateDirectory(Path.GetDirectoryName(_sessionFile)!);
            using var writer = new StreamWriter(new FileStream(_sessionFile, FileMode.CreateNew, FileAccess.Write, FileShare.Read), new System.Text.UTF8Encoding(false));
            foreach (var e in _fileEntries) writer.Write(PiJson.Stringify(e) + "\n");
            _flushed = true;
        }
        else
        {
            File.AppendAllText(_sessionFile, PiJson.Stringify(entry) + "\n", new System.Text.UTF8Encoding(false));
        }
    }

    private string AppendEntry(JsonObject entry)
    {
        var previousLeaf = _leafId;
        _fileEntries.Add(entry);
        var id = PiJson.Str(entry, "id")!;
        _byId[id] = entry;
        _leafId = id;
        try
        {
            Persist(entry);
        }
        catch
        {
            _fileEntries.RemoveAt(_fileEntries.Count - 1);
            _byId.Remove(id);
            _leafId = previousLeaf;
            throw;
        }
        return id;
    }

    private string GenerateId()
    {
        for (var i = 0; i < 100; i++)
        {
            var id = PiJson.RandomHex(4);
            if (!_byId.ContainsKey(id)) return id;
        }
        return PiJson.RandomHex(16);
    }

    private JsonObject BaseEntry(string type, string id) => new()
    {
        ["type"] = type,
        ["id"] = id,
        ["parentId"] = _leafId,
        ["timestamp"] = PiJson.TimestampIso(),
    };

    public string AppendMessage(JsonObject message)
    {
        var entry = BaseEntry("message", GenerateId());
        entry["message"] = message;
        return AppendEntry(entry);
    }

    public string AppendThinkingLevelChange(string level)
    {
        var entry = BaseEntry("thinking_level_change", GenerateId());
        entry["thinkingLevel"] = level;
        return AppendEntry(entry);
    }

    public string AppendModelChange(string provider, string modelId)
    {
        var entry = BaseEntry("model_change", GenerateId());
        entry["provider"] = provider;
        entry["modelId"] = modelId;
        return AppendEntry(entry);
    }

    public JsonObject AppendUsage(string kind, string provider, string model, JsonObject usage, string? note = null)
    {
        var entry = BaseEntry("usage", GenerateId());
        entry["kind"] = kind;
        entry["provider"] = provider;
        entry["model"] = model;
        entry["usage"] = usage.DeepClone();
        if (!string.IsNullOrEmpty(note)) entry["note"] = note;
        AppendEntry(entry);
        return entry;
    }

    public string AppendCompaction(string summary, string firstKeptEntryId, int tokensBefore, JsonNode? details = null, bool? fromHook = null, JsonObject? usage = null, JsonObject? systemMessage = null)
    {
        var entry = BaseEntry("compaction", GenerateId());
        entry["summary"] = summary;
        entry["firstKeptEntryId"] = firstKeptEntryId;
        entry["tokensBefore"] = tokensBefore;
        if (details is not null) entry["details"] = details.DeepClone();
        if (usage is not null) entry["usage"] = usage.DeepClone();
        if (fromHook is not null) entry["fromHook"] = fromHook.Value;
        var currentSystem = systemMessage ?? Transcript.GetCurrentSystemMessage(BuildSessionProjection().Messages);
        if (currentSystem is not null)
        {
            var copy = (JsonObject)currentSystem.DeepClone();
            if (DateTimeOffset.TryParse(PiJson.Str(entry, "timestamp"), out var dto))
                copy["timestamp"] = dto.ToUnixTimeMilliseconds();
            else copy["timestamp"] = PiJson.NowMs();
            entry["systemMessage"] = copy;
        }
        return AppendEntry(entry);
    }

    public string AppendBranchSummary(string fromId, string summary, JsonNode? details = null, JsonObject? usage = null, bool? fromHook = null)
    {
        var entry = BaseEntry("branch_summary", GenerateId());
        entry["fromId"] = fromId;
        entry["summary"] = summary;
        if (details is not null) entry["details"] = details.DeepClone();
        if (usage is not null) entry["usage"] = usage.DeepClone();
        if (fromHook is not null) entry["fromHook"] = fromHook.Value;
        return AppendEntry(entry);
    }

    public string AppendCustomEntry(string customType, JsonNode? data = null)
    {
        var entry = BaseEntry("custom", GenerateId());
        entry["customType"] = customType;
        if (data is not null) entry["data"] = data.DeepClone();
        return AppendEntry(entry);
    }

    public string AppendCustomMessageEntry(string customType, JsonNode content, bool display, JsonNode? details = null)
    {
        var entry = BaseEntry("custom_message", GenerateId());
        entry["customType"] = customType;
        entry["content"] = content.DeepClone();
        entry["display"] = display;
        if (details is not null) entry["details"] = details.DeepClone();
        return AppendEntry(entry);
    }

    public string AppendLabel(string targetId, string? label)
    {
        var entry = BaseEntry("label", GenerateId());
        entry["targetId"] = targetId;
        if (label is not null) entry["label"] = label;
        var id = AppendEntry(entry);
        if (!string.IsNullOrEmpty(label))
        {
            _labelsById[targetId] = label;
            _labelTimestampsById[targetId] = PiJson.Str(entry, "timestamp")!;
        }
        else
        {
            _labelsById.Remove(targetId);
            _labelTimestampsById.Remove(targetId);
        }
        return id;
    }

    public string AppendSessionInfo(string? name)
    {
        var entry = BaseEntry("session_info", GenerateId());
        if (name is not null)
        {
            var sanitized = System.Text.RegularExpressions.Regex.Replace(name, "[\r\n]+", " ").Trim();
            entry["name"] = sanitized;
        }
        return AppendEntry(entry);
    }

    public string AppendContextEdit(string targetId, JsonObject? replacement)
    {
        var entry = BaseEntry("context_edit", GenerateId());
        entry["targetId"] = targetId;
        entry["replacement"] = replacement is null ? null : replacement.DeepClone();
        return AppendEntry(entry);
    }

    public string AppendMessage(JsonObject message, out string entryId) { entryId = AppendMessage(message); return entryId; }

    public string? CreateBranchedSession(string leafId)
    {
        var path = BuildSessionPath(_fileEntries.Where(e => PiJson.Str(e, "type") != "session").ToList(), leafId, _byId);
        if (path.Count == 0) throw new InvalidOperationException($"Entry {leafId} not found");
        var previousFile = _sessionFile;
        var pathWithoutLabels = new List<JsonObject>();
        var replacementByLabelId = new Dictionary<string, string>();
        var pendingLabelIds = new List<string>();
        string? pathParentId = null;
        foreach (var entry in path)
        {
            var type = PiJson.Str(entry, "type");
            if (type == "label") { pendingLabelIds.Add(PiJson.Str(entry, "id")!); continue; }
            foreach (var lid in pendingLabelIds) replacementByLabelId[lid] = PiJson.Str(entry, "id")!;
            pendingLabelIds.Clear();
            var copy = (JsonObject)entry.DeepClone();
            copy["parentId"] = pathParentId;
            if (type == "compaction")
            {
                var fk = PiJson.Str(copy, "firstKeptEntryId");
                if (fk == PiJson.Str(entry, "id")) copy["firstKeptEntryId"] = copy["id"]?.DeepClone();
                else if (fk is not null && replacementByLabelId.TryGetValue(fk, out var rep)) copy["firstKeptEntryId"] = rep;
            }
            pathWithoutLabels.Add(copy);
            pathParentId = PiJson.Str(entry, "id");
        }
        var newSessionId = PiJson.UuidV7();
        var timestamp = PiJson.TimestampIso();
        var header = new JsonObject
        {
            ["type"] = "session",
            ["version"] = CurrentSessionVersion,
            ["id"] = newSessionId,
            ["timestamp"] = timestamp,
            ["cwd"] = _cwd,
        };
        if (_persist && previousFile is not null) header["parentSession"] = previousFile;
        var pathEntryIds = pathWithoutLabels.Select(e => PiJson.Str(e, "id")!).ToHashSet();
        var labelEntries = new List<JsonObject>();
        var parentId = PiJson.Str(pathWithoutLabels[^1], "id");
        var labelsToWrite = _labelsById.Where(kv => pathEntryIds.Contains(kv.Key)).ToList();
        foreach (var (targetId, label) in labelsToWrite)
        {
            var id = GenerateId();
            while (pathEntryIds.Contains(id)) id = GenerateId();
            var le = new JsonObject
            {
                ["type"] = "label",
                ["id"] = id,
                ["parentId"] = parentId,
                ["timestamp"] = _labelTimestampsById.GetValueOrDefault(targetId) ?? timestamp,
                ["targetId"] = targetId,
                ["label"] = label,
            };
            pathEntryIds.Add(id);
            labelEntries.Add(le);
            parentId = id;
        }
        if (_persist)
        {
            var fileTimestamp = timestamp.Replace(':', '-').Replace('.', '-');
            var newFile = Path.Combine(_sessionDir, $"{fileTimestamp}_{newSessionId}.jsonl");
            Directory.CreateDirectory(_sessionDir);
            _fileEntries = new List<JsonObject> { header };
            _fileEntries.AddRange(pathWithoutLabels);
            _fileEntries.AddRange(labelEntries);
            _sessionId = newSessionId;
            _sessionFile = newFile;
            BuildIndex();
            if (HasConversation()) { RewriteFile(); _flushed = true; } else _flushed = false;
            return newFile;
        }
        _fileEntries = new List<JsonObject> { header };
        _fileEntries.AddRange(pathWithoutLabels);
        _fileEntries.AddRange(labelEntries);
        _sessionId = newSessionId;
        _sessionFile = null;
        BuildIndex();
        return null;
    }

    public void ResetForFork(string? parentSession)
    {
        var previousFile = parentSession;
        NewSession(null, null);
        if (previousFile is not null)
        {
            _fileEntries[0]!["parentSession"] = previousFile;
        }
    }

    public void ResetToBranched(string leafId)
    {
        if (_persist) { CreateBranchedSession(leafId); return; }
        var path = BuildSessionPath(_fileEntries.Where(e => PiJson.Str(e, "type") != "session").ToList(), leafId, _byId);
        if (path.Count == 0) throw new InvalidOperationException($"Entry {leafId} not found");
        var header = (JsonObject)_fileEntries[0]!.DeepClone();
        var newId = PiJson.UuidV7();
        header["id"] = newId;
        header["version"] = CurrentSessionVersion;
        header["timestamp"] = PiJson.TimestampIso();
        _fileEntries = new List<JsonObject> { header };
        string? parentId = null;
        foreach (var entry in path)
        {
            var copy = (JsonObject)entry.DeepClone();
            copy["parentId"] = parentId;
            _fileEntries.Add(copy);
            parentId = PiJson.Str(entry, "id");
        }
        _sessionId = newId;
        _sessionFile = null;
        BuildIndex();
    }

    public void Branch(string branchFromId)
    {
        if (!_byId.ContainsKey(branchFromId)) throw new InvalidOperationException($"Entry {branchFromId} not found");
        _leafId = branchFromId;
    }

    public void ResetLeaf()
    {
        _leafId = null;
    }

    public string BranchWithSummary(string? branchFromId, string summary, JsonNode? details = null, bool? fromHook = null, JsonObject? usage = null)
    {
        if (branchFromId is not null && !_byId.ContainsKey(branchFromId))
            throw new InvalidOperationException($"Entry {branchFromId} not found");
        var fromId = _leafId ?? "root";
        _leafId = branchFromId;
        var entry = new JsonObject
        {
            ["type"] = "branch_summary",
            ["id"] = GenerateId(),
            ["parentId"] = branchFromId,
            ["timestamp"] = PiJson.TimestampIso(),
            ["fromId"] = fromId,
            ["summary"] = summary,
        };
        if (details is not null) entry["details"] = details.DeepClone();
        if (usage is not null) entry["usage"] = usage.DeepClone();
        if (fromHook is not null) entry["fromHook"] = fromHook.Value;
        return AppendEntry(entry);
    }

    public List<JsonObject> GetBranchForLeaf(string? leafId)
    {
        if (leafId is null) return [];
        var index = _byId;
        var path = new List<JsonObject>();
        var current = index.GetValueOrDefault(leafId);
        var guard = 0;
        while (current is not null && guard++ < 100000)
        {
            path.Add(current);
            var parent = PiJson.Str(current, "parentId");
            current = parent is not null ? index.GetValueOrDefault(parent) : null;
        }
        path.Reverse();
        return path;
    }

    public JsonObject? GetEntry(string id) => _byId.GetValueOrDefault(id);

    public string? GetLabel(string id) => _labelsById.GetValueOrDefault(id);

    public string? GetSessionName()
    {
        var name = _fileEntries.Where(e => PiJson.Str(e, "type") == "session_info")
            .Select(e => PiJson.Str(e, "name")?.Trim())
            .LastOrDefault();
        return string.IsNullOrEmpty(name) ? null : name;
    }

    public List<JsonObject> GetBranch()
    {
        var index = _byId;
        var leaf = _leafId is not null ? index.GetValueOrDefault(_leafId) : _fileEntries.LastOrDefault(e => PiJson.Str(e, "type") != "session");
        var path = new List<JsonObject>();
        var current = leaf;
        var guard = 0;
        while (current is not null && guard++ < 100000)
        {
            path.Add(current);
            var parent = PiJson.Str(current, "parentId");
            current = parent is not null ? index.GetValueOrDefault(parent) : null;
        }
        path.Reverse();
        return path;
    }

    public List<JsonObject> BuildContextEntries()
    {
        var path = BuildSessionPath(_fileEntries.Where(e => PiJson.Str(e, "type") != "session").ToList(), _leafId, _byId);
        JsonObject? compaction = null;
        foreach (var entry in path)
            if (PiJson.Str(entry, "type") == "compaction") compaction = entry;
        if (compaction is null) return path;
        var compIdx = path.FindIndex(e => PiJson.Str(e, "id") == PiJson.Str(compaction, "id"));
        if (compIdx < 0) return path;
        var result = new List<JsonObject> { compaction };
        var foundFirstKept = false;
        var firstKeptId = PiJson.Str(compaction, "firstKeptEntryId");
        for (var i = 0; i < compIdx; i++)
        {
            var entry = path[i];
            if (PiJson.Str(entry, "id") == firstKeptId) foundFirstKept = true;
            var isSystemMessage = PiJson.Str(entry, "type") == "message" && PiJson.Str(PiJson.Obj(entry, "message"), "role") == "system";
            if (foundFirstKept && !isSystemMessage) result.Add(entry);
        }
        for (var i = compIdx + 1; i < path.Count; i++) result.Add(path[i]);
        return result;
    }

    public static List<JsonObject> BuildSessionPath(List<JsonObject> entries, string? leafId, Dictionary<string, JsonObject>? byId = null)
    {
        var index = byId ?? entries.Where(e => PiJson.Str(e, "id") is not null).Select(e => (e, id: PiJson.Str(e, "id")!)).GroupBy(x => x.id).ToDictionary(g => g.Key, g => g.First().e);
        if (leafId is null && leafId != "") { }
        if (leafId == null && byId is null && entries.Count == 0) return [];
        JsonObject? leaf;
        if (leafId == "-none-") return [];
        if (!string.IsNullOrEmpty(leafId)) leaf = index.GetValueOrDefault(leafId);
        else leaf = entries.LastOrDefault();
        leaf ??= entries.LastOrDefault();
        if (leaf is null) return [];
        var path = new List<JsonObject>();
        var current = leaf;
        while (current is not null)
        {
            path.Add(current);
            var parent = PiJson.Str(current, "parentId");
            current = parent is not null ? index.GetValueOrDefault(parent) : null;
        }
        path.Reverse();
        return path;
    }

    public List<JsonObject> GetBranchEntries()
    {
        var all = _fileEntries.Where(e => PiJson.Str(e, "type") != "session").ToList();
        return BuildSessionPath(all, _leafId, _byId);
    }

    public SessionProjection BuildSessionProjection()
    {
        var all = _fileEntries.Where(e => PiJson.Str(e, "type") != "session").ToList();
        var path = BuildSessionPath(all, _leafId, _byId);
        var thinking = "off";
        (string, string)? model = null;
        foreach (var entry in path)
        {
            var type = PiJson.Str(entry, "type");
            if (type == "thinking_level_change") thinking = PiJson.Str(entry, "thinkingLevel") ?? thinking;
            else if (type == "model_change") model = (PiJson.Str(entry, "provider") ?? "", PiJson.Str(entry, "modelId") ?? "");
            else if (type == "message" && PiJson.Obj(entry, "message") is { } msg && PiJson.Str(msg, "role") == "assistant")
                model = (PiJson.Str(msg, "provider") ?? "", PiJson.Str(msg, "model") ?? "");
        }
        var contextEntries = BuildContextEntries();
        var edits = new Dictionary<string, JsonObject>();
        foreach (var entry in contextEntries)
            if (PiJson.Str(entry, "type") == "context_edit" && PiJson.Str(entry, "targetId") is { } target)
                edits[target] = entry;
        var projected = new List<ProjectedSessionEntry>();
        for (var i = 0; i < contextEntries.Count; i++)
        {
            var source = contextEntries[i];
            List<JsonObject> messages;
            if (PiJson.Str(source, "type") == "compaction" && i > 0) messages = [];
            else messages = ProjectEntry(source, edits.GetValueOrDefault(PiJson.Str(source, "id") ?? ""));
            projected.Add(new ProjectedSessionEntry { SourceEntry = source, Messages = messages });
        }
        return new SessionProjection
        {
            Entries = projected,
            Messages = projected.SelectMany(p => p.Messages).ToList(),
            ThinkingLevel = thinking,
            Model = model,
        };
    }

    public (List<JsonObject> Messages, string ThinkingLevel, (string, string)? Model) BuildSessionContext()
    {
        var p = BuildSessionProjection();
        return (p.Messages, p.ThinkingLevel, p.Model);
    }

    private static List<JsonObject> ProjectEntry(JsonObject entry, JsonObject? edit)
    {
        var messages = EntryToContextMessages(entry);
        if (edit is null) return messages;
        if (!edit.TryGetPropertyValue("replacement", out var replacement) || replacement is null) return [];
        var replacementContent = PiJson.Obj(edit, "replacement") is { } ro && ro.TryGetPropertyValue("content", out var rc) ? rc : null;
        var result = new List<JsonObject>();
        foreach (var message in messages)
        {
            var role = PiJson.Str(message, "role");
            if (role is not ("user" or "assistant" or "toolResult" or "custom"))
            {
                result.Add(message);
                continue;
            }
            var copy = (JsonObject)message.DeepClone();
            if ((role is "assistant" or "toolResult") && replacementContent is JsonValue rv && rv.TryGetValue<string>(out var text))
                copy["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = text });
            else
                copy["content"] = replacementContent?.DeepClone();
            result.Add(copy);
        }
        return result;
    }

    public static List<JsonObject> EntryToContextMessages(JsonObject entry)
    {
        var type = PiJson.Str(entry, "type");
        if (type == "message")
        {
            var message = PiJson.Obj(entry, "message");
            if (message is null) return [];
            var copy = (JsonObject)message.DeepClone();
            var role = PiJson.Str(copy, "role");
            if (role == "system" && (!copy.TryGetPropertyValue("content", out var c) || c is null)) copy["content"] = "";
            else if (role is "user" or "assistant" or "toolResult" && (!copy.TryGetPropertyValue("content", out var c2) || c2 is null)) copy["content"] = new JsonArray();
            return [copy];
        }
        if (type == "custom_message")
        {
            var msg = new JsonObject
            {
                ["role"] = "custom",
                ["customType"] = PiJson.Str(entry, "customType") ?? "",
                ["content"] = entry.TryGetPropertyValue("content", out var content) && content is not null ? content.DeepClone() : new JsonArray(),
                ["display"] = PiJson.Bool(entry, "display") ?? false,
                ["timestamp"] = TimestampToMs(PiJson.Str(entry, "timestamp")),
            };
            if (entry.TryGetPropertyValue("details", out var details) && details is not null) msg["details"] = details.DeepClone();
            return [msg];
        }
        if (type == "branch_summary" && !string.IsNullOrEmpty(PiJson.Str(entry, "summary")))
        {
            return [new JsonObject
            {
                ["role"] = "branchSummary",
                ["summary"] = PiJson.Str(entry, "summary")!,
                ["fromId"] = PiJson.Str(entry, "fromId"),
                ["timestamp"] = TimestampToMs(PiJson.Str(entry, "timestamp")),
            }];
        }
        if (type == "compaction")
        {
            var summary = new JsonObject
            {
                ["role"] = "compactionSummary",
                ["summary"] = PiJson.Str(entry, "summary") ?? "",
                ["tokensBefore"] = PiJson.Long(entry, "tokensBefore") ?? 0,
                ["timestamp"] = TimestampToMs(PiJson.Str(entry, "timestamp")),
            };
            if (PiJson.Obj(entry, "systemMessage") is { } sys) return [(JsonObject)sys.DeepClone(), summary];
            return [summary];
        }
        return [];
    }

    private static long TimestampToMs(string? iso)
    {
        if (iso is null) return 0;
        return DateTimeOffset.TryParse(iso, out var dto) ? dto.ToUnixTimeMilliseconds() : 0;
    }

    public List<JsonObject> GetTree()
    {
        var entries = Entries;
        var nodes = entries.ToDictionary(e => PiJson.Str(e, "id")!, e =>
        {
            var node = new JsonObject { ["entry"] = e.DeepClone(), ["children"] = new JsonArray() };
            if (_labelsById.TryGetValue(PiJson.Str(e, "id")!, out var label))
            {
                node["label"] = label;
                if (_labelTimestampsById.TryGetValue(PiJson.Str(e, "id")!, out var lts)) node["labelTimestamp"] = lts;
            }
            return node;
        });
        var roots = new JsonArray();
        foreach (var entry in entries)
        {
            var id = PiJson.Str(entry, "id")!;
            var parentId = PiJson.Str(entry, "parentId");
            if (parentId is null || !nodes.ContainsKey(parentId))
            {
                roots.Add(nodes[id]);
            }
            else
            {
                (nodes[parentId]["children"] as JsonArray)!.Add(nodes[id]);
            }
        }
        return roots.Select(r => (JsonObject)r!).ToList();
    }

    public static List<JsonObject> LoadEntriesFromFile(string filePath, out bool missingTrailingNewline)
    {
        missingTrailingNewline = false;
        var resolved = PiPaths.NormalizePath(filePath);
        if (!File.Exists(resolved)) return [];
        var entries = new List<JsonObject>();
        var bytes = File.ReadAllBytes(resolved);
        var content = System.Text.Encoding.UTF8.GetString(bytes);
        if (content.Length == 0) return entries;
        var lines = content.Split('\n');
        foreach (var raw in lines)
        {
            var line = raw.TrimEnd('\r');
            if (string.IsNullOrWhiteSpace(line)) continue;
            try
            {
                if (PiJson.Parse(line) is JsonObject obj) entries.Add(obj);
            }
            catch
            {
                // Malformed lines are skipped.
            }
        }
        if (entries.Count == 0) return entries;
        var header = entries[0];
        if (PiJson.Str(header, "type") != "session" || PiJson.Str(header, "id") is null) return [];
        if (content.Length > 0 && !content.EndsWith('\n'))
        {
            missingTrailingNewline = true;
            File.AppendAllText(resolved, "\n", new System.Text.UTF8Encoding(false));
        }
        return entries;
    }

    public static List<JsonObject> LoadEntriesFromFile(string filePath) => LoadEntriesFromFile(filePath, out _);

    private static bool MigrateToCurrentVersion(List<JsonObject> entries)
    {
        var header = entries.FirstOrDefault(e => PiJson.Str(e, "type") == "session");
        var version = PiJson.Long(header, "version") ?? 1;
        if (version >= CurrentSessionVersion) return false;
        if (version < 2) MigrateV1ToV2(entries);
        if (version < 3) MigrateV2ToV3(entries);
        return true;
    }

    private static void MigrateV1ToV2(List<JsonObject> entries)
    {
        var ids = new HashSet<string>();
        string? prevId = null;
        foreach (var entry in entries)
        {
            if (PiJson.Str(entry, "type") == "session")
            {
                entry["version"] = 2;
                continue;
            }
            string id;
            do { id = PiJson.RandomHex(4); } while (!ids.Add(id));
            entry["id"] = id;
            entry["parentId"] = prevId;
            prevId = id;
            if (PiJson.Str(entry, "type") == "compaction" && entry.TryGetPropertyValue("firstKeptEntryIndex", out var idxNode) && idxNode is not null)
            {
                var idx = (int)(PiJson.ToLong(idxNode) ?? -1);
                if (idx >= 0 && idx < entries.Count && PiJson.Str(entries[idx], "type") != "session")
                    entry["firstKeptEntryId"] = PiJson.Str(entries[idx], "id");
                entry.Remove("firstKeptEntryIndex");
            }
        }
    }

    private static void MigrateV2ToV3(List<JsonObject> entries)
    {
        foreach (var entry in entries)
        {
            if (PiJson.Str(entry, "type") == "session")
            {
                entry["version"] = 3;
                continue;
            }
            if (PiJson.Str(entry, "type") == "message" && PiJson.Obj(entry, "message") is { } msg && PiJson.Str(msg, "role") == "hookMessage")
                msg["role"] = "custom";
        }
    }

    private static string? ReadSessionCwd(string filePath)
    {
        try
        {
            var entries = LoadEntriesFromFileNoRepair(filePath);
            var header = entries.FirstOrDefault(e => PiJson.Str(e, "type") == "session");
            return PiJson.Str(header, "cwd");
        }
        catch { return null; }
    }

    private static List<JsonObject> LoadEntriesFromFileNoRepair(string filePath)
    {
        var entries = new List<JsonObject>();
        try
        {
            foreach (var raw in File.ReadLines(filePath))
            {
                if (string.IsNullOrWhiteSpace(raw)) continue;
                try { if (PiJson.Parse(raw) is JsonObject o) entries.Add(o); } catch { }
                if (entries.Count > 0) break; // header discovery only needs the first valid entry
            }
        }
        catch { }
        return entries;
    }

    private static bool SessionCwdMatches(string? cwd, string resolvedCwd) =>
        !string.IsNullOrEmpty(cwd) && PiPaths.PathsEqual(PiPaths.ResolvePath(cwd), resolvedCwd);

    public static string? FindById(string cwd, string id, string? sessionDir = null)
    {
        var dir = sessionDir is not null ? PiPaths.NormalizePath(sessionDir) : PiPaths.GetDefaultSessionDir(cwd, PiPaths.GetAgentDir());
        var filterCwd = sessionDir is not null && !PiPaths.PathsEqual(dir, PiPaths.GetDefaultSessionDir(cwd, PiPaths.GetAgentDir()));
        if (!Directory.Exists(dir)) return null;
        var resolvedCwd = PiPaths.ResolvePath(cwd);
        foreach (var file in Directory.EnumerateFiles(dir, "*.jsonl"))
        {
            var entries = LoadEntriesFromFileNoRepair(file);
            var header = entries.FirstOrDefault(e => PiJson.Str(e, "type") == "session");
            if (PiJson.Str(header, "id") != id) continue;
            if (filterCwd && !SessionCwdMatches(PiJson.Str(header, "cwd"), resolvedCwd)) continue;
            return file;
        }
        return null;
    }

    public static string? FindMostRecentSession(string sessionDir, string? cwd = null)
    {
        var resolvedDir = PiPaths.NormalizePath(sessionDir);
        var resolvedCwd = cwd is not null ? PiPaths.ResolvePath(cwd) : null;
        try
        {
            var files = Directory.EnumerateFiles(resolvedDir, "*.jsonl")
                .Select(f => new { f, mtime = File.GetLastWriteTimeUtc(f) })
                .OrderByDescending(x => x.mtime)
                .Select(x => x.f);
            foreach (var file in files)
            {
                var header = LoadEntriesFromFileNoRepair(file).FirstOrDefault(e => PiJson.Str(e, "type") == "session");
                if (header is null) continue;
                if (resolvedCwd is null || SessionCwdMatches(PiJson.Str(header, "cwd"), resolvedCwd)) return file;
            }
        }
        catch { }
        return null;
    }

    public static List<SessionInfo> List(string cwd, string? sessionDir = null)
    {
        var dir = sessionDir is not null ? PiPaths.NormalizePath(sessionDir) : PiPaths.GetDefaultSessionDir(cwd, PiPaths.GetAgentDir());
        var filterCwd = sessionDir is not null && !PiPaths.PathsEqual(dir, PiPaths.GetDefaultSessionDir(cwd, PiPaths.GetAgentDir()));
        var resolvedCwd = PiPaths.ResolvePath(cwd);
        return ListFromDir(dir).Where(s => !filterCwd || SessionCwdMatches(s.Cwd, resolvedCwd)).OrderByDescending(s => s.Modified).ToList();
    }

    public static List<SessionInfo> ListAll(string? sessionDir = null)
    {
        if (sessionDir is not null) return ListFromDir(PiPaths.NormalizePath(sessionDir)).OrderByDescending(s => s.Modified).ToList();
        var sessionsDir = PiPaths.GetSessionsDir(PiPaths.GetAgentDir());
        if (!Directory.Exists(sessionsDir)) return [];
        var all = new List<SessionInfo>();
        foreach (var dir in Directory.EnumerateDirectories(sessionsDir))
            all.AddRange(ListFromDir(dir));
        return all.OrderByDescending(s => s.Modified).ToList();
    }

    private static List<SessionInfo> ListFromDir(string dir)
    {
        var result = new List<SessionInfo>();
        if (!Directory.Exists(dir)) return result;
        foreach (var file in Directory.EnumerateFiles(dir, "*.jsonl"))
        {
            try
            {
                var entries = LoadEntriesFromFileNoRepair(file);
                var header = entries.FirstOrDefault(e => PiJson.Str(e, "type") == "session");
                if (header is null) continue;
                // Re-read full file for metadata.
                var allEntries = new List<JsonObject>();
                foreach (var raw in File.ReadLines(file))
                {
                    if (string.IsNullOrWhiteSpace(raw)) continue;
                    try { if (PiJson.Parse(raw) is JsonObject o) allEntries.Add(o); } catch { }
                }
                if (allEntries.Count == 0) continue;
                var headerObj = allEntries[0];
                if (PiJson.Str(headerObj, "type") != "session" || PiJson.Str(headerObj, "id") is null) continue;
                var h = headerObj;
                string? name = null;
                var messageCount = 0;
                var firstMessage = "";
                var texts = new List<string>();
                long? lastActivityMs = null;
                foreach (var entry in allEntries.Skip(1))
                {
                    var type = PiJson.Str(entry, "type");
                    if (type == "session_info") name = PiJson.Str(entry, "name")?.Trim() is { Length: > 0 } n ? n : null;
                    if (type != "message") continue;
                    messageCount++;
                    var msg = PiJson.Obj(entry, "message");
                    if (msg is null) continue;
                    var role = PiJson.Str(msg, "role");
                    if (role is not ("user" or "assistant")) continue;
                    long? activity = PiJson.Long(msg, "timestamp");
                    if (activity is null && DateTimeOffset.TryParse(PiJson.Str(entry, "timestamp"), out var eto)) activity = eto.ToUnixTimeMilliseconds();
                    if (activity is not null) lastActivityMs = lastActivityMs is null ? activity.Value : Math.Max(lastActivityMs.Value, activity.Value);
                    var text = ExtractTextContent(msg);
                    if (string.IsNullOrEmpty(text)) continue;
                    texts.Add(text);
                    if (string.IsNullOrEmpty(firstMessage) && role == "user") firstMessage = text;
                }
                DateTime created = DateTimeOffset.TryParse(PiJson.Str(h, "timestamp"), out var cto) ? cto.UtcDateTime : File.GetCreationTimeUtc(file);
                var modified = lastActivityMs is not null ? DateTimeOffset.FromUnixTimeMilliseconds(lastActivityMs.Value).UtcDateTime : (DateTimeOffset.TryParse(PiJson.Str(h, "timestamp"), out var mto) ? mto.UtcDateTime : File.GetLastWriteTimeUtc(file));
                result.Add(new SessionInfo
                {
                    Path = file,
                    Id = PiJson.Str(h, "id")!,
                    Cwd = PiJson.Str(h, "cwd") ?? "",
                    Name = string.IsNullOrEmpty(name) ? null : name,
                    ParentSessionPath = PiJson.Str(h, "parentSession"),
                    Created = created,
                    Modified = modified,
                    MessageCount = messageCount,
                    FirstMessage = string.IsNullOrEmpty(firstMessage) ? "(no messages)" : firstMessage,
                    AllMessagesText = string.Join(" ", texts),
                });
            }
            catch { }
        }
        return result;
    }

    public static string ExtractTextContent(JsonObject message)
    {
        if (!message.TryGetPropertyValue("content", out var content) || content is null) return "";
        if (content is JsonValue v && v.TryGetValue<string>(out var s)) return s;
        if (content is JsonArray arr)
            return string.Join(" ", arr.OfType<JsonObject>().Where(b => PiJson.Str(b, "type") == "text").Select(b => PiJson.Str(b, "text") ?? ""));
        return "";
    }
}
