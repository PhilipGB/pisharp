using System.Text.Json.Nodes;
using PiSharp.Core.Json;

namespace PiSharp.Core.Durable;

public sealed class StorageRequestError : Exception
{
    public StorageRequestError(string message) : base(message) { }
}

public sealed class DurableMemoryStorage
{
    private sealed class DocState
    {
        public JsonObject Record = new();
        public List<JsonObject> Revisions = new();
        public List<int> Ids = new();
        public int? CurrentId;
    }
    private sealed class DocAction
    {
        public JsonObject? Create;
        public JsonObject? Content;
        public bool Retire;
    }

    private readonly Dictionary<int, string> _recordTypes = new();
    private readonly Dictionary<int, JsonObject> _conversations = new();
    private readonly List<int> _conversationIds = new();
    private readonly Dictionary<int, List<int>> _conversationIdsByOwnerConversation = new();
    private readonly Dictionary<int, List<int>> _conversationIdsByOwnerTask = new();
    private readonly Dictionary<int, JsonObject> _entries = new();
    private readonly Dictionary<int, List<int>> _entryIds = new();
    private readonly Dictionary<int, List<int>> _headEntryIds = new();
    private readonly Dictionary<int, int> _entryCommitSeqs = new();
    private readonly Dictionary<int, JsonObject> _tasks = new();
    private readonly List<int> _taskIds = new();
    private readonly Dictionary<string, List<int>> _taskIdsByStatus = new();
    private readonly Dictionary<int, JsonObject> _submissions = new();
    private readonly List<int> _submissionIds = new();
    private readonly Dictionary<string, List<int>> _submissionIdsByStatus = new();
    private readonly Dictionary<(int, string), int> _submissionIdsByRequest = new();
    private readonly Dictionary<int, DocState> _documents = new();
    private readonly Dictionary<string, DocState> _documentAddresses = new();
    private readonly Dictionary<string, List<int>> _documentIdsByScope = new();
    private int _nextId = 2;
    private int _nextSeq = 1;
    private bool _closed;

    private static int Id(JsonNode? n) => n is JsonValue v ? (v.TryGetValue<int>(out var i) ? i : (int)(v.TryGetValue<double>(out var d) ? d : 0)) : 0;
    private static string? Str(JsonNode? n, string key) => n is JsonObject o ? PiJson.Str(o, key) : null;
    private static int? IntOf(JsonNode? n, string key) => n is JsonObject o ? (o[key] is JsonValue v ? (v.TryGetValue<int>(out var i) ? i : (int?)(v.TryGetValue<double>(out var d) ? (int)d : null)) : null) : null;
    private static bool BoolOf(JsonNode? n, string key) => n is JsonObject o && o[key] is JsonValue v && v.TryGetValue<bool>(out var b) && b;
    private static readonly int[] Statuses = { 0 };

    private void AssertOpen() { if (_closed) throw new InvalidOperationException("MemoryStorage is closed"); }
    private static int InsertSorted(List<int> ids, int id) { var idx = ids.BinarySearch(id); if (idx < 0) idx = ~idx; ids.Insert(idx, id); return idx; }
    private static void RemoveSorted(List<int> ids, int id) { var idx = ids.BinarySearch(id); if (idx >= 0) ids.RemoveAt(idx); }
    private static void InsertMapId(Dictionary<int, List<int>> map, int key, int id)
    {
        if (!map.TryGetValue(key, out var ids)) { ids = new(); map[key] = ids; }
        InsertSorted(ids, id);
    }
    private readonly Dictionary<string, List<int>> _taskStatusIndex = new() { ["pending"] = new(), ["running"] = new(), ["waiting"] = new(), ["sleeping"] = new(), ["completing"] = new(), ["terminal"] = new() };
    private readonly Dictionary<string, List<int>> _submissionStatusIndex = new() { ["queued"] = new(), ["placed"] = new(), ["done"] = new(), ["unanswered"] = new() };

    private static string ScopeKey(JsonObject scope)
    {
        var kind = PiJson.Str(scope, "kind");
        return kind switch
        {
            "session" => "[\"session\"]",
            "conversation" => $"[\"conversation\",{IntOf(scope, "conversationId")}]",
            "task" => $"[\"task\",{IntOf(scope, "taskId")}]",
            _ => "[]",
        };
    }
    private static string AddressKey(JsonObject record)
    {
        var scopeObj = record["scope"] as JsonObject ?? new JsonObject();
        var key = PiJson.Str(record, "key");
        return $"{PiJson.Str(record, "kind")}|{ScopeKey(scopeObj)}|{(key is null ? "singleton" : "family:" + key)}";
    }
    private static string RecordAddressKey(JsonObject record) => AddressKey(record);
    private static bool IsCurrentOnly(JsonObject record)
    {
        var scope = record["scope"] as JsonObject;
        return PiJson.Str(scope, "kind") != "conversation" || PiJson.Str(record, "history") == "latest";
    }
    private static bool IsAliveAt(JsonObject record, JsonNode? at)
    {
        if (at is JsonValue av && av.TryGetValue<string>(out var s) && s == "current") return record["retiredAt"] is null;
        var atNum = Id(at);
        var created = IntOf(record, "createdAt") ?? 0;
        var retired = IntOf(record, "retiredAt");
        return created <= atNum && (retired is null || atNum < retired.Value);
    }
    private static string? TableContaining(Dictionary<int, string> types, int id) => types.TryGetValue(id, out var t) ? t : null;

    private (List<int> Seqs, List<(int Index, int Seq)> Receipts, string? Refusal) CommitCore(JsonArray batches)
    {
        AssertOpen();
        var seqs = new List<int>();
        var receipts = new List<(int, int)>();
        string? refusal = null;
        foreach (var batchNode in batches)
        {
            var writes = batchNode as JsonArray ?? new JsonArray();
            try
            {
                PrepareAndApply(writes, _nextSeq + seqs.Count, seqs.Count);
                seqs.Add(_nextSeq + seqs.Count);
            }
            catch (Exception ex) { refusal = ex.Message; break; }
        }
        return (seqs, receipts, refusal);
    }

    private void PrepareAndApply(JsonArray writes, int seq, int batchIndex)
    {
        // clone writes
        var cloned = writes.Select(w => (JsonObject)w!.DeepClone()).ToList();
        // global id checks
        var claimed = new Dictionary<int, string>();
        foreach (var w in cloned)
        {
            var type = PiJson.Str(w, "type") ?? "";
            if (type is "document.change" or "document.retire") continue;
            var isDoc = type is "document.create" or "document.copy";
            var table = isDoc ? "document" : type;
            var id = isDoc ? Id(w["record"]?["id"]) : Id(w["value"]?["id"]);
            var existing = TableContaining(_recordTypes, id);
            var earlier = claimed.TryGetValue(id, out var cl) ? cl : null;
            if (table is "conversation" or "entry" or "document")
            {
                if (existing is not null) throw new InvalidOperationException($"ID {id} already belongs to {existing}");
                if (earlier is not null) throw new InvalidOperationException($"ID {id} is written more than once");
            }
            else
            {
                if (existing is not null && existing != table) throw new InvalidOperationException($"ID {id} already belongs to {existing}");
                if (earlier is not null && earlier != table) throw new InvalidOperationException($"ID {id} is written as two record types");
            }
            claimed[id] = table;
        }
        // document actions
        var actions = new Dictionary<int, DocAction>();
        foreach (var w in cloned)
        {
            var type = PiJson.Str(w, "type") ?? "";
            if (type is not ("document.create" or "document.change" or "document.retire")) continue;
            var id = type == "document.create" ? Id(w["record"]?["id"]) : Id(w["id"]);
            if (!actions.TryGetValue(id, out var action)) { action = new DocAction(); actions[id] = action; }
            if (type == "document.create")
            {
                if (action.Create is not null || action.Content is not null) throw new InvalidOperationException($"Document {id} has more than one content command");
                action.Create = w["record"] as JsonObject; action.Content = w["content"] as JsonObject;
            }
            else if (type == "document.change")
            {
                if (action.Content is not null) throw new InvalidOperationException($"Document {id} has more than one content command");
                action.Content = w["content"] as JsonObject;
            }
            else { if (action.Retire) throw new InvalidOperationException($"Document {id} is retired more than once"); action.Retire = true; }
        }
        var liveCounts = new Dictionary<string, int>();
        foreach (var (id, action) in actions)
        {
            _documents.TryGetValue(id, out var existing);
            if (action.Create is null && existing is null) throw new InvalidOperationException($"Unknown document: {id}");
            if (action.Create is not null && existing is not null) throw new InvalidOperationException($"Document {id} already exists");
            if (existing?.Record["retiredAt"] is not null) throw new InvalidOperationException($"Document {id} is retired");
            if (PiJson.Str(action.Content, "kind") == "delta")
            {
                var prev = existing?.Revisions.LastOrDefault();
                if (prev is null) throw new InvalidOperationException($"Document {id} delta has no base");
                if (IntOf(prev, "version") != IntOf(action.Content, "version")) throw new InvalidOperationException($"Document {id} version transition requires a base");
            }
            var key = action.Create is null ? RecordAddressKey(existing!.Record) : RecordAddressKey(action.Create);
            _documentAddresses.TryGetValue(key, out var address);
            var currentId = address?.CurrentId;
            var live = liveCounts.TryGetValue(key, out var lc) ? lc : (currentId is null ? 0 : 1);
            if (action.Retire && currentId == id) live--;
            if (action.Create is not null && !action.Retire) live++;
            liveCounts[key] = live;
        }
        foreach (var live in liveCounts.Values) if (live > 1) throw new InvalidOperationException("Document address already has a current incarnation");
        // apply table writes
        foreach (var w in cloned)
        {
            var type = PiJson.Str(w, "type") ?? "";
            if (type == "conversation" && w["value"] is JsonObject value)
            {
                var id = Id(value["id"]);
                _recordTypes[id] = "conversation"; _conversations[id] = value; InsertSorted(_conversationIds, id);
                if (value["owner"] is JsonObject owner)
                {
                    InsertMapId(_conversationIdsByOwnerConversation, IntOf(owner, "conversationId") ?? 0, id);
                    InsertMapId(_conversationIdsByOwnerTask, IntOf(owner, "taskId") ?? 0, id);
                }
                _nextId = Math.Max(_nextId, id + 1);
            }
            else if (type == "entry" && w["value"] is JsonObject entry)
            {
                var id = Id(entry["id"]); var conv = IntOf(entry, "conversationId") ?? 0;
                _recordTypes[id] = "entry"; _entries[id] = entry; _entryCommitSeqs[id] = seq;
                if (!_entryIds.TryGetValue(conv, out var ids)) { ids = new(); _entryIds[conv] = ids; }
                InsertSorted(ids, id);
                if (entry["head"] is not null)
                {
                    if (!_headEntryIds.TryGetValue(conv, out var headIds)) { headIds = new(); _headEntryIds[conv] = headIds; }
                    InsertSorted(headIds, id);
                }
                _nextId = Math.Max(_nextId, id + 1);
            }
            else if (type == "task" && w["value"] is JsonObject task)
            {
                var id = Id(task["id"]);
                _recordTypes[id] = "task";
                var status = PiJson.Str(task["state"] as JsonObject, "status") ?? "pending";
                if (!_tasks.TryGetValue(id, out var prev))
                {
                    InsertSorted(_taskIds, id); InsertSorted(_taskStatusIndex[status], id);
                }
                else
                {
                    var prevStatus = PiJson.Str(prev["state"] as JsonObject, "status") ?? "pending";
                    if (prevStatus != status) { RemoveSorted(_taskStatusIndex[prevStatus], id); InsertSorted(_taskStatusIndex[status], id); }
                }
                _tasks[id] = task;
                _nextId = Math.Max(_nextId, id + 1);
            }
            else if (type == "submission" && w["value"] is JsonObject sub)
            {
                var id = Id(sub["id"]);
                _recordTypes[id] = "submission";
                var status = PiJson.Str(sub, "status") ?? "queued";
                _submissions.TryGetValue(id, out var prev);
                if (prev is null) { InsertSorted(_submissionIds, id); InsertSorted(_submissionStatusIndex[status], id); }
                else
                {
                    var prevStatus = PiJson.Str(prev, "status") ?? "queued";
                    if (prevStatus != status) { RemoveSorted(_submissionStatusIndex[prevStatus], id); InsertSorted(_submissionStatusIndex[status], id); }
                }
                if (prev is not null && PiJson.Str(prev, "requestId") is { } prevReq)
                {
                    var pk = (IntOf(prev, "conversationId") ?? 0, prevReq);
                    if (_submissionIdsByRequest.TryGetValue(pk, out var existingId) && existingId == id) _submissionIdsByRequest.Remove(pk);
                }
                _submissions[id] = sub;
                if (PiJson.Str(sub, "requestId") is { } req) _submissionIdsByRequest[(IntOf(sub, "conversationId") ?? 0, req)] = id;
                _nextId = Math.Max(_nextId, id + 1);
            }
        }
        // apply document actions
        foreach (var (id, action) in actions)
        {
            DocState? stored = _documents.GetValueOrDefault(id);
            if (action.Create is not null)
            {
                var record = (JsonObject)action.Create.DeepClone();
                record["createdAt"] = seq;
                if (action.Retire) record["retiredAt"] = seq;
                stored = new DocState { Record = record, Revisions = new() { AddSeq(action.Content!, seq) } };
                _recordTypes[id] = "document"; _documents[id] = stored;
                var key = RecordAddressKey(record);
                if (!_documentAddresses.TryGetValue(key, out var address)) { address = new DocState(); _documentAddresses[key] = address; }
                InsertSorted(address.Ids, id);
                var scopeKey = ScopeKey(record["scope"] as JsonObject ?? new JsonObject());
                if (!_documentIdsByScope.TryGetValue(scopeKey, out var scopeIds)) { scopeIds = new(); _documentIdsByScope[scopeKey] = scopeIds; }
                InsertSorted(scopeIds, id);
                _nextId = Math.Max(_nextId, id + 1);
            }
            else if (action.Content is not null && stored is not null)
            {
                var revision = AddSeq(action.Content, seq);
                if (PiJson.Str(revision, "kind") == "base" && IsCurrentOnly(stored.Record)) stored.Revisions = new() { revision };
                else stored.Revisions.Add(revision);
            }
            if (action.Retire && action.Create is null && stored is not null)
            {
                stored.Record = (JsonObject)stored.Record.DeepClone();
                stored.Record["retiredAt"] = seq;
            }
            if (action.Retire && stored is not null && IsCurrentOnly(stored.Record)) stored.Revisions = new();
            if (stored is not null && (action.Create is not null || action.Retire))
            {
                var key = RecordAddressKey(stored.Record);
                if (_documentAddresses.TryGetValue(key, out var address))
                {
                    if (action.Retire && address.CurrentId == id) address.CurrentId = null;
                    if (action.Create is not null && !action.Retire) address.CurrentId = id;
                }
            }
        }
        _nextSeq = seq + 1;
    }

    private static JsonObject AddSeq(JsonObject content, int seq)
    {
        var clone = (JsonObject)content.DeepClone();
        clone["seq"] = seq;
        return clone;
    }

    public JsonObject Commit(JsonArray batches)
    {
        var receipts = new JsonArray();
        var seqs = new List<int>();
        string? refusal = null;
        var idx = 0;
        foreach (var batchNode in batches)
        {
            var writes = batchNode as JsonArray ?? new JsonArray();
            var seq = _nextSeq;
            try { PrepareAndApply(writes, seq, idx); }
            catch (Exception ex) { refusal = ex.Message; break; }
            if (!seqs.Contains(seq)) seqs.Add(seq);
            receipts.Add(new JsonObject { ["index"] = idx, ["seq"] = seq });
            // prepareAndApply advances _nextSeq
            idx++;
        }
        var result = new JsonObject { ["kind"] = refusal is null ? "stored" : "refused", ["stored"] = seqs.Count };
        if (refusal is not null) result["refused"] = refusal;
        result["receipts"] = receipts;
        return result;
    }

    public async Task<JsonObject> CommitAsync(JsonArray batches, Action<int, int>? receive = null)
    {
        await Task.CompletedTask;
        var receipts = new List<(int, int)>();
        var seqs = new List<int>();
        string? refusal = null;
        var idx = 0;
        foreach (var batchNode in batches)
        {
            var writes = batchNode as JsonArray ?? new JsonArray();
            var seq = _nextSeq;
            try { PrepareAndApply(writes, seq, idx); }
            catch (Exception ex) { refusal = ex.Message; break; }
            seqs.Add(seq);
            receipts.Add((idx, seq));
            idx++;
        }
        foreach (var (i, s) in receipts) receive?.Invoke(i, s);
        var result = new JsonObject { ["kind"] = refusal is null ? "stored" : "refused", ["stored"] = seqs.Count };
        if (refusal is not null) result["refused"] = refusal;
        return result;
    }

    public int MintId() { AssertOpen(); return _nextId++; }
    public JsonObject? Conversation(int id) { AssertOpen(); return _conversations.TryGetValue(id, out var v) ? (JsonObject)v.DeepClone() : null; }

    private static (string Order, int? After) ScanStart(string? requested, JsonObject? cursor, string fallback)
    {
        if (requested is not null && requested is not ("ascending" or "descending"))
            throw new StorageRequestError($"Invalid scan order: {requested}");
        if (cursor is null) return (requested ?? fallback, null);
        if (cursor["after"] is not JsonValue av || !(av.TryGetValue<int>(out var after) || (av.TryGetValue<double>(out var d) && (after = (int)d) == d)))
            throw new StorageRequestError("Invalid storage cursor");
        var stored = PiJson.Str(cursor, "order");
        if (stored is not null && stored is not ("ascending" or "descending")) throw new StorageRequestError("Invalid storage cursor");
        var order = stored ?? fallback;
        if (requested is not null && requested != order) throw new StorageRequestError($"The cursor continues a {order} scan; the query asks for {requested}");
        return (order, after);
    }

    private static JsonObject PageOf(List<JsonObject> values, int limit, string order)
    {
        var items = values.Take(limit).ToList();
        var page = new JsonObject { ["items"] = new JsonArray(items.Select(v => (JsonNode?)v.DeepClone()).ToArray()) };
        if (values.Count > limit)
            page["next"] = new JsonObject { ["after"] = Id(items[^1]["id"]), ["order"] = order };
        return page;
    }

    public JsonObject ScanConversations(JsonObject query, int limit, JsonObject? cursor)
    {
        AssertOpen();
        var requested = PiJson.Str(query, "order");
        var (order, after) = ScanStart(requested, cursor, "ascending");
        IEnumerable<int> ids;
        if (query["ownerTaskId"] is not null) ids = _conversationIdsByOwnerTask.GetValueOrDefault(Id(query["ownerTaskId"])) ?? new();
        else if (query["ownerConversationId"] is not null) ids = _conversationIdsByOwnerConversation.GetValueOrDefault(Id(query["ownerConversationId"])) ?? new();
        else ids = _conversationIds;
        var ordered = order == "ascending" ? ids.Where(i => after is null || i > after) : ids.Where(i => after is null || i < after).Reverse();
        var values = new List<JsonObject>();
        var ownerConversation = IntOf(query, "ownerConversationId");
        foreach (var id in ordered)
        {
            if (values.Count > limit) break;
            var value = _conversations[id];
            if (ownerConversation is not null && IntOf(value["owner"], "conversationId") != ownerConversation) continue;
            values.Add(value);
        }
        return PageOf(values, limit, order);
    }

    public JsonObject? Entry(int? conversationId, int id)
    {
        AssertOpen();
        if (conversationId is null)
        {
            if (!_entries.TryGetValue(id, out var e)) return null;
            return new JsonObject { ["entry"] = e.DeepClone(), ["commitSeq"] = _entryCommitSeqs[id] };
        }
        var found = VisibleEntries(conversationId.Value, id, id, descending: true).FirstOrDefault();
        if (found is null) return null;
        return new JsonObject { ["entry"] = found.DeepClone(), ["commitSeq"] = _entryCommitSeqs[id] };
    }

    private IEnumerable<JsonObject> VisibleEntries(int conversationId, int? minId, int? maxId, bool descending)
    {
        if (!_conversations.ContainsKey(conversationId)) throw new StorageRequestError($"Unknown conversation: {conversationId}");
        if (descending)
        {
            var current = conversationId; var upper = maxId ?? int.MaxValue;
            while (true)
            {
                var ids = _entryIds.GetValueOrDefault(current) ?? new();
                for (var i = ids.Count - 1; i >= 0; i--)
                {
                    if (ids[i] > upper) continue;
                    if (minId is not null && ids[i] < minId.Value) break;
                    yield return _entries[ids[i]];
                }
                var conv = _conversations[current];
                if (conv["parent"] is not JsonObject parent) break;
                var at = IntOf(parent, "at") ?? 0;
                upper = Math.Min(upper, at);
                if (minId is not null && upper < minId.Value) break;
                current = IntOf(parent, "conversationId") ?? 0;
            }
        }
        else
        {
            var segments = new List<(int ConversationId, int Upper)>();
            var current = conversationId; var upper = maxId ?? int.MaxValue;
            while (true)
            {
                segments.Add((current, upper));
                var conv = _conversations[current];
                if (conv["parent"] is not JsonObject parent) break;
                upper = Math.Min(upper, IntOf(parent, "at") ?? 0);
                if (minId is not null && upper < minId.Value) break;
                current = IntOf(parent, "conversationId") ?? 0;
            }
            segments.Reverse();
            foreach (var (segConv, segUpper) in segments)
            {
                var ids = _entryIds.GetValueOrDefault(segConv) ?? new();
                foreach (var id in ids)
                {
                    if (minId is not null && id < minId.Value) continue;
                    if (id > segUpper) break;
                    yield return _entries[id];
                }
            }
        }
    }

    public JsonObject ScanEntries(JsonObject query, int limit, JsonObject? cursor)
    {
        AssertOpen();
        var requested = PiJson.Str(query, "order");
        var (order, after) = ScanStart(requested, cursor, "descending");
        int? min = IntOf(query, "minEntryId"); int? max = IntOf(query, "maxEntryId");
        if (after is not null && order == "descending") max = Math.Min(max ?? after.Value, after.Value - 1);
        if (after is not null && order == "ascending") min = Math.Max(min ?? after.Value, after.Value + 1);
        var values = new List<JsonObject>();
        var convId = IntOf(query, "conversationId") ?? 0;
        foreach (var entry in VisibleEntries(convId, min, max, order == "descending"))
        {
            values.Add(entry);
            if (values.Count > limit) break;
        }
        return PageOf(values, limit, order);
    }

    public JsonObject? FindLatestHeadMarker(int conversationId, int? atOrBefore)
    {
        AssertOpen();
        if (!_conversations.ContainsKey(conversationId)) throw new StorageRequestError($"Unknown conversation: {conversationId}");
        var current = conversationId; var upper = atOrBefore ?? int.MaxValue;
        while (true)
        {
            var ids = _headEntryIds.GetValueOrDefault(current) ?? new();
            var idx = ids.FindLastIndex(id => id <= upper);
            if (idx >= 0)
            {
                var e = (JsonObject)_entries[ids[idx]].DeepClone();
                return e;
            }
            var conv = _conversations[current];
            if (conv["parent"] is not JsonObject parent) return null;
            upper = Math.Min(upper, IntOf(parent, "at") ?? 0);
            current = IntOf(parent, "conversationId") ?? 0;
        }
    }

    public JsonObject? GetTask(int id) { AssertOpen(); return _tasks.TryGetValue(id, out var v) ? (JsonObject)v.DeepClone() : null; }

    public JsonObject ScanTasks(JsonObject query, int limit, JsonObject? cursor)
    {
        AssertOpen();
        var requested = PiJson.Str(query, "order");
        var (order, after) = ScanStart(requested, cursor, "ascending");
        var status = PiJson.Str(query, "status");
        IEnumerable<int> ids = status is null ? _taskIds : _taskStatusIndex.GetValueOrDefault(status) ?? new();
        var ordered = order == "ascending" ? ids.Where(i => after is null || i > after) : ids.Where(i => after is null || i < after).Reverse();
        var values = new List<JsonObject>();
        var conv = IntOf(query, "conversationId"); var kind = PiJson.Str(query, "kind");
        bool? abort = query["abortRequested"] is JsonValue av && av.TryGetValue<bool>(out var ab) ? ab : null;
        bool? bg = query["background"] is JsonValue bv && bv.TryGetValue<bool>(out var b) ? b : null;
        foreach (var id in ordered)
        {
            if (values.Count > limit) break;
            var value = _tasks[id];
            if (conv is not null && IntOf(value, "conversationId") != conv) continue;
            if (kind is not null && PiJson.Str(value, "kind") != kind) continue;
            if (abort is not null && BoolOf(value, "abortRequested") != abort.Value) continue;
            if (bg is not null && BoolOf(value, "background") != bg.Value) continue;
            values.Add(value);
        }
        return PageOf(values, limit, order);
    }

    public JsonObject? Submission(int id) { AssertOpen(); return _submissions.TryGetValue(id, out var v) ? (JsonObject)v.DeepClone() : null; }

    public JsonObject ScanSubmissions(JsonObject query, int limit, JsonObject? cursor)
    {
        AssertOpen();
        var requested = PiJson.Str(query, "order");
        var (order, after) = ScanStart(requested, cursor, "ascending");
        var status = PiJson.Str(query, "status");
        IEnumerable<int> ids = status is null ? _submissionIds : _submissionStatusIndex.GetValueOrDefault(status) ?? new();
        var ordered = order == "ascending" ? ids.Where(i => after is null || i > after) : ids.Where(i => after is null || i < after).Reverse();
        var values = new List<JsonObject>();
        var conv = IntOf(query, "conversationId");
        foreach (var id in ordered)
        {
            if (values.Count > limit) break;
            var value = _submissions[id];
            if (conv is not null && IntOf(value, "conversationId") != conv) continue;
            values.Add(value);
        }
        return PageOf(values, limit, order);
    }

    public JsonObject? SubmissionByRequest(int conversationId, string requestId)
    {
        AssertOpen();
        if (!_submissionIdsByRequest.TryGetValue((conversationId, requestId), out var id)) return null;
        return _submissions.TryGetValue(id, out var v) ? (JsonObject)v.DeepClone() : null;
    }

    public JsonObject? FindDocument(JsonObject address, JsonNode? at)
    {
        AssertOpen();
        var key = AddressKey(address);
        if (!_documentAddresses.TryGetValue(key, out var index)) return null;
        if (at is JsonValue av && av.TryGetValue<string>(out var s) && s == "current")
            return index.CurrentId is null ? null : (JsonObject)_documents[index.CurrentId.Value].Record.DeepClone();
        foreach (var id in index.Ids)
        {
            var record = _documents[id].Record;
            if (IsAliveAt(record, at)) return (JsonObject)record.DeepClone();
        }
        return null;
    }

    public JsonObject? Document(int id, JsonNode? at)
    {
        AssertOpen();
        if (!_documents.TryGetValue(id, out var stored)) return null;
        var isCurrent = at is JsonValue cv && cv.TryGetValue<string>(out var cs) && cs == "current";
        if (!isCurrent && IsCurrentOnly(stored.Record)) throw new StorageRequestError($"Document {id} does not retain historical content");
        if (!IsAliveAt(stored.Record, at)) return null;
        var atNum = isCurrent ? int.MaxValue : Id(at);
        var revisions = isCurrent ? stored.Revisions : stored.Revisions.Where(r => (IntOf(r, "seq") ?? 0) <= atNum).ToList();
        var baseIndex = revisions.FindLastIndex(r => PiJson.Str(r, "kind") == "base");
        if (baseIndex < 0) throw new InvalidOperationException($"Document {id} is missing a required base");
        var baseRev = revisions[baseIndex];
        var valueObj = baseRev["value"] is JsonObject vo ? (JsonObject)vo.DeepClone() : new JsonObject();
        // Apply simple delta ops if present: arrays like ["s", path, value] / ["d", path] / ["r", path, value]
        for (var i = baseIndex + 1; i < revisions.Count; i++)
        {
            var rev = revisions[i];
            if (PiJson.Str(rev, "kind") != "delta") continue;
            if (IntOf(rev, "version") != IntOf(baseRev, "version")) throw new InvalidOperationException($"Document {id} crosses a stored version boundary without a base");
            if (rev["ops"] is JsonArray ops) ApplyOps(valueObj, ops);
        }
        return new JsonObject
        {
            ["record"] = stored.Record.DeepClone(), ["version"] = IntOf(baseRev, "version"),
            ["value"] = valueObj, ["deltasSinceBase"] = revisions.Count - baseIndex - 1,
        };
    }

    private static void ApplyOps(JsonObject root, JsonArray ops)
    {
        foreach (var opNode in ops)
        {
            if (opNode is not JsonArray op || op.Count < 2) continue;
            var kind = op[0]?.GetValue<string>();
            var path = ParsePath(op[1]);
            if (kind == "r" && op.Count >= 3) SetAt(root, path, op[2]?.DeepClone());
            else if (kind == "d") DeleteAt(root, path);
            else if (kind == "s" && op.Count >= 3) SetAt(root, path, op[2]?.DeepClone());
            else if (kind == "a" && op.Count >= 3) SetAt(root, path, op[2]?.DeepClone());
        }
    }
    private static List<string> ParsePath(JsonNode? node) => (node as JsonArray)?.Select(p => p?.ToString() ?? "").ToList() ?? new();
    private static void SetAt(JsonObject root, List<string> path, JsonNode? value)
    {
        if (path.Count == 0) return;
        JsonObject cur = root;
        for (var i = 0; i < path.Count - 1; i++)
        {
            if (cur[path[i]] is not JsonObject next) { next = new JsonObject(); cur[path[i]] = next; }
            cur = next;
        }
        cur[path[^1]] = value;
    }
    private static void DeleteAt(JsonObject root, List<string> path)
    {
        if (path.Count == 0) return;
        JsonObject cur = root;
        for (var i = 0; i < path.Count - 1; i++)
            if (cur[path[i]] is not JsonObject next) return; else cur = next;
        cur.Remove(path[^1]);
    }

    public JsonObject ScanDocuments(JsonObject query, int limit, JsonObject? cursor)
    {
        AssertOpen();
        var scopeKey = ScopeKey(query["scope"] as JsonObject ?? new JsonObject());
        var ids = _documentIdsByScope.GetValueOrDefault(scopeKey) ?? new();
        int? after = null;
        if (cursor is not null)
        {
            if (cursor["after"] is not JsonValue av || !av.TryGetValue<int>(out var a)) throw new StorageRequestError("Invalid storage cursor");
            after = a;
        }
        var start = after is null ? 0 : ids.FindIndex(i => i > after.Value);
        if (start < 0) start = ids.Count;
        var values = new List<JsonObject>();
        var kind = PiJson.Str(query, "kind"); var at = query["at"];
        for (var i = start; i < ids.Count && values.Count <= limit; i++)
        {
            var record = _documents[ids[i]].Record;
            if (kind is not null && PiJson.Str(record, "kind") != kind) continue;
            if (IsAliveAt(record, at)) values.Add(record);
        }
        return PageOf(values, limit, "ascending");
    }

    public void Close() { _closed = true; }
}
