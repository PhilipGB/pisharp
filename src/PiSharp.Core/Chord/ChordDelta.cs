using System.Globalization;
using System.Text.Json.Nodes;
using PiSharp.Core.Json;

namespace PiSharp.Core.Chord;

public sealed class ChordUnsafePathError : Exception
{
    public JsonNode? Segment { get; }
    public ChordUnsafePathError(JsonNode? segment) : base($"unsafe path segment: {FormatSeg(segment)}") { Segment = segment?.DeepClone(); }
    private static string FormatSeg(JsonNode? seg)
    {
        if (seg is JsonValue v && v.TryGetValue<string>(out var s)) return s;
        return seg?.ToJsonString(PiJson.CompactOptions) ?? "null";
    }
}

public sealed class ChordPathError : Exception
{
    public JsonNode? PathValue { get; }
    public ChordPathError(JsonNode? path) : base($"unresolvable path: {PiJson.Stringify(path)}") { PathValue = path?.DeepClone(); }
}

public sealed class ChordTypeError : Exception
{
    public ChordTypeError(string message) : base(message) { Data["name"] = "TypeError"; }
}

public static class ChordDelta
{
    public static readonly HashSet<string> ReservedSegments = new(StringComparer.Ordinal) { "__proto__", "constructor", "prototype" };

    public static JsonNode? Clone(JsonNode? n) => n?.DeepClone();

    private static bool IsStringSeg(JsonNode? seg, out string s)
    {
        if (seg is JsonValue v && v.TryGetValue<string>(out var str)) { s = str; return true; }
        s = ""; return false;
    }

    private static bool IsIntSeg(JsonNode? seg, out long n)
    {
        if (seg is JsonValue v)
        {
            if (v.TryGetValue<long>(out var l)) { n = l; return true; }
            if (v.TryGetValue<int>(out var i)) { n = i; return true; }
            if (v.TryGetValue<double>(out var d) && double.IsFinite(d) && Math.Floor(d) == d && d >= int.MinValue && d <= int.MaxValue) { n = (long)d; return true; }
        }
        n = 0; return false;
    }

    private static bool PathIsStringArray(JsonNode? path, out List<string> keys)
    {
        keys = new List<string>();
        if (path is JsonArray arr)
            foreach (var s in arr)
            {
                if (!IsStringSeg(s, out var str)) return false;
                keys.Add(str);
            }
        return path is JsonArray;
    }

    private static string PathKey(JsonNode? path) => PiJson.Stringify(path);

    public static void AssertSafePath(JsonNode? pathNode)
    {
        if (pathNode is not JsonArray path) throw new ChordTypeError("path is not an array");
        foreach (var seg in path)
        {
            if (IsStringSeg(seg, out var s))
            {
                if (ReservedSegments.Contains(s)) throw new ChordUnsafePathError(seg);
            }
            else if (IsIntSeg(seg, out var n))
            {
                if (n < 0) throw new ChordUnsafePathError(seg);
            }
            else throw new ChordUnsafePathError(seg);
        }
    }

    private static void AssertPathArg(JsonNode? p, bool nonEmpty)
    {
        if (p is not JsonArray arr) throw new ChordTypeError("path is not an array");
        if (nonEmpty && arr.Count == 0) throw new ChordTypeError("path is empty");
        AssertSafePath(arr);
    }

    private static void AssertPermutation(JsonNode? value)
    {
        if (value is not JsonArray arr) throw new ChordTypeError("m permutation is not an array");
        var seen = new bool[arr.Count];
        foreach (var item in arr)
        {
            if (!IsIntSeg(item, out var idx) || idx < 0 || idx >= arr.Count || seen[idx])
                throw new ChordTypeError("m permutation is not a bijection");
            seen[idx] = true;
        }
    }

    private static long IntValue(JsonNode? n) => IsIntSeg(n, out var v) ? v : throw new ChordTypeError("expected integer");

    public static void AssertValidOp(JsonNode? op)
    {
        if (op is not JsonArray arr || arr.Count == 0) throw new ChordTypeError("op is not a tuple");
        var verb = IsStringSeg(arr[0], out var s) ? s : arr[0]?.ToJsonString(PiJson.CompactOptions) ?? "undefined";
        switch (verb)
        {
            case "r":
                if (arr.Count != 2) throw new ChordTypeError("r arity"); return;
            case "s":
                if (arr.Count != 3) throw new ChordTypeError("s arity"); AssertPathArg(arr[1], true); return;
            case "d":
                if (arr.Count != 2) throw new ChordTypeError("d arity"); AssertPathArg(arr[1], true); return;
            case "a":
                if (arr.Count != 3 || !IsStringSeg(arr[2], out _)) throw new ChordTypeError("a shape");
                AssertPathArg(arr[1], true); return;
            case "t":
                if (arr.Count != 3 || !IsIntSeg(arr[2], out var cnt) || cnt < 0) throw new ChordTypeError("t shape");
                AssertPathArg(arr[1], true); return;
            case "p":
                if (arr.Count != 5) throw new ChordTypeError("p arity");
                AssertPathArg(arr[1], false);
                if (!IsIntSeg(arr[2], out var index) || index < 0) throw new ChordTypeError("p index");
                if (!IsIntSeg(arr[3], out var remove) || remove < 0) throw new ChordTypeError("p remove");
                if (arr[4] is not JsonArray) throw new ChordTypeError("p items");
                return;
            case "m":
                if (arr.Count != 3) throw new ChordTypeError("m arity");
                AssertPathArg(arr[1], false); AssertPermutation(arr[2]); return;
            default:
                throw new ChordTypeError($"unknown op verb: {verb}");
        }
    }

    public static void AssertValidWireOp(JsonNode? op)
    {
        if (op is not JsonArray arr || arr.Count == 0) throw new ChordTypeError("op is not a tuple");
        var verb = IsStringSeg(arr[0], out var s) ? s : arr[0]?.ToJsonString(PiJson.CompactOptions) ?? "undefined";
        void OkRef(JsonNode? r)
        {
            if (IsIntSeg(r, out var id)) { if (id < 0) throw new ChordTypeError("bad path id"); return; }
            if (r is not JsonArray) throw new ChordTypeError("path is not an array");
            AssertSafePath(r);
        }
        switch (verb)
        {
            case "r":
                if (arr.Count != 2) throw new ChordTypeError("r arity"); return;
            case "s":
                if (arr.Count == 3) OkRef(arr[1]);
                else if (arr.Count != 2) throw new ChordTypeError("s arity");
                return;
            case "d":
                if (arr.Count == 2) OkRef(arr[1]);
                else if (arr.Count != 1) throw new ChordTypeError("d arity");
                return;
            case "a":
                if (arr.Count == 3) { OkRef(arr[1]); if (!IsStringSeg(arr[2], out _)) throw new ChordTypeError("a value"); }
                else if (arr.Count == 2) { if (!IsStringSeg(arr[1], out _)) throw new ChordTypeError("a value"); }
                else throw new ChordTypeError("a arity");
                return;
            case "t":
                if (arr.Count == 3) { OkRef(arr[1]); if (!IsIntSeg(arr[2], out var c) || c < 0) throw new ChordTypeError("t count"); }
                else if (arr.Count == 2) { if (!IsIntSeg(arr[1], out var c2) || c2 < 0) throw new ChordTypeError("t count"); }
                else throw new ChordTypeError("t arity");
                return;
            case "p":
            {
                JsonNode? i, r, items;
                if (arr.Count == 5) { OkRef(arr[1]); i = arr[2]; r = arr[3]; items = arr[4]; }
                else if (arr.Count == 4) { i = arr[1]; r = arr[2]; items = arr[3]; }
                else throw new ChordTypeError("p arity");
                if (items is not JsonArray) throw new ChordTypeError("p items");
                if (!IsIntSeg(i, out var ii) || ii < 0) throw new ChordTypeError("p index");
                if (!IsIntSeg(r, out var rr) || rr < 0) throw new ChordTypeError("p remove");
                return;
            }
            case "m":
                if (arr.Count == 3) OkRef(arr[1]);
                else if (arr.Count != 2) throw new ChordTypeError("m arity");
                AssertPermutation(arr[^1]);
                return;
            case "#":
                if (arr.Count != 3 || !IsIntSeg(arr[1], out var id) || id < 0 || arr[2] is not JsonArray)
                    throw new ChordTypeError("# shape");
                AssertSafePath(arr[2]); return;
            default:
                throw new ChordTypeError($"unknown op verb: {verb}");
        }
    }

    private static JsonNode? ResolveValue(JsonNode? root, JsonArray path)
    {
        var node = root;
        foreach (var seg in path)
        {
            if (node is JsonObject obj && IsStringSeg(seg, out var key))
            {
                if (!obj.TryGetPropertyValue(key, out node)) throw new ChordPathError(path);
            }
            else if (node is JsonArray arr && IsIntSeg(seg, out var idx))
            {
                if (idx < 0 || idx >= arr.Count) throw new ChordPathError(path);
                node = arr[(int)idx];
            }
            else
            {
                if (node is JsonArray) throw new ChordUnsafePathError(seg);
                throw new ChordPathError(path);
            }
        }
        return node;
    }

    private static JsonNode ResolveContainer(JsonNode? root, JsonArray path)
    {
        var node = ResolveValue(root, path);
        if (node is JsonObject || node is JsonArray) return node;
        throw new ChordPathError(path);
    }

    private static JsonArray SubPath(JsonArray path, int count)
    {
        var arr = new JsonArray();
        for (var i = 0; i < count; i++) arr.Add(path[i]?.DeepClone());
        return arr;
    }

    public static JsonNode? Apply(JsonNode? target, JsonArray ops)
    {
        JsonNode? root = target;
        foreach (var opNode in ops)
        {
            AssertValidOp(opNode);
            var op = (JsonArray)opNode!;
            var verb = op[0]!.GetValue<string>();
            if (verb == "r") { root = op[1]?.DeepClone(); continue; }
            var path = (JsonArray)op[1]!;
            AssertSafePath(path);
            if (verb == "p")
            {
                var targetNode = path.Count == 0 ? root : ResolveValue(root, path);
                if (targetNode is not JsonArray arr) throw new ChordPathError(path);
                var index = (int)IntValue(op[2]);
                var remove = (int)IntValue(op[3]);
                for (var i = 0; i < remove && index < arr.Count; i++) arr.RemoveAt(index);
                var items = (JsonArray)op[4]!;
                var insertAt = Math.Min(index, arr.Count);
                foreach (var item in items) arr.Insert(insertAt++, item?.DeepClone());
                continue;
            }
            if (verb == "m")
            {
                var targetNode = path.Count == 0 ? root : ResolveValue(root, path);
                var perm = (JsonArray)op[2]!;
                if (targetNode is not JsonArray arr || arr.Count != perm.Count) throw new ChordPathError(path);
                var previous = arr.Select(x => x?.DeepClone()).ToList();
                arr.Clear();
                foreach (var pi in perm) arr.Add(previous[(int)IntValue(pi)]?.DeepClone());
                continue;
            }
            if (path.Count == 0) throw new ChordPathError(path);
            var parentPath = SubPath(path, path.Count - 1);
            var parent = ResolveContainer(root, parentPath);
            var keyNode = path[^1];
            if (parent is JsonArray parentArr)
            {
                if (!IsIntSeg(keyNode, out var idx)) throw new ChordUnsafePathError(keyNode);
                if (idx > parentArr.Count) throw new ChordUnsafePathError(keyNode);
                int key = (int)idx;
                if (verb == "s")
                {
                    if (key == parentArr.Count) parentArr.Add(op[2]?.DeepClone());
                    else parentArr[key] = op[2]?.DeepClone();
                }
                else if (verb == "d")
                {
                    if (key >= parentArr.Count) throw new ChordPathError(path);
                    parentArr.RemoveAt(key);
                }
                else
                {
                    var current = key < parentArr.Count && parentArr[key] is JsonValue sv && sv.TryGetValue<string>(out var cs) ? cs : null;
                    if (current is null) throw new ChordPathError(path);
                    if (verb == "a") parentArr[key] = current + (op[2]!.GetValue<string>());
                    else parentArr[key] = current[(int)IntValue(op[2])..];
                }
            }
            else
            {
                var parentObj = (JsonObject)parent;
                if (!IsStringSeg(keyNode, out var key)) throw new ChordUnsafePathError(keyNode);
                if (verb == "s") parentObj[key] = op[2]?.DeepClone();
                else if (verb == "d") parentObj.Remove(key);
                else
                {
                    var current = parentObj.TryGetPropertyValue(key, out var cv) && cv is JsonValue sv && sv.TryGetValue<string>(out var cs) ? cs : null;
                    if (current is null) throw new ChordPathError(path);
                    if (verb == "a") parentObj[key] = current + op[2]!.GetValue<string>();
                    else parentObj[key] = current[(int)IntValue(op[2])..];
                }
            }
        }
        return root;
    }

    public static JsonNode? ApplyImmutable(JsonNode? target, JsonArray ops) => Apply(target?.DeepClone(), (JsonArray)ops.DeepClone());
    public static JsonNode? ApplyImmutableBatches(JsonNode? target, JsonArray batches)
    {
        JsonNode? root = target?.DeepClone();
        foreach (var batch in batches)
        {
            var arr = (JsonArray)batch!.DeepClone();
            root = Apply(root, arr);
        }
        return root;
    }

    public sealed class Encoder
    {
        private readonly HashSet<string> _seen = new(StringComparer.Ordinal);
        private readonly Dictionary<string, int> _ids = new(StringComparer.Ordinal);
        private int _nextId;
        private string? _previous;

        public JsonArray Encode(JsonArray ops)
        {
            _previous = null;
            var output = new JsonArray();
            foreach (var opNode in ops)
            {
                var op = (JsonArray)opNode!;
                var verb = op[0]!.GetValue<string>();
                if (verb == "r")
                {
                    output.Add(op.DeepClone());
                    _seen.Clear(); _ids.Clear(); _nextId = 0; _previous = null;
                    continue;
                }
                var path = (JsonArray)op[1]!;
                var key = PathKey(path);
                if (key == _previous)
                {
                    output.Add(verb switch
                    {
                        "s" => new JsonArray("s", op[2]?.DeepClone()),
                        "d" => new JsonArray("d"),
                        "a" => new JsonArray("a", op[2]?.DeepClone()),
                        "t" => new JsonArray("t", op[2]?.DeepClone()),
                        "p" => new JsonArray("p", op[2]?.DeepClone(), op[3]?.DeepClone(), op[4]?.DeepClone()),
                        "m" => new JsonArray("m", op[2]?.DeepClone()),
                        _ => throw new ChordTypeError("unknown op verb"),
                    });
                    continue;
                }
                JsonNode reference;
                if (_ids.TryGetValue(key, out var existing)) reference = JsonValue.Create(existing)!;
                else if (_seen.Contains(key))
                {
                    var id = _nextId++;
                    _ids[key] = id;
                    output.Add(new JsonArray("#", id, path.DeepClone()));
                    reference = JsonValue.Create(id)!;
                }
                else
                {
                    _seen.Add(key);
                    reference = path.DeepClone();
                }
                switch (verb)
                {
                    case "s": output.Add(new JsonArray("s", reference, op[2]?.DeepClone())); break;
                    case "d": output.Add(new JsonArray("d", reference)); break;
                    case "a": output.Add(new JsonArray("a", reference, op[2]?.DeepClone())); break;
                    case "t": output.Add(new JsonArray("t", reference, op[2]?.DeepClone())); break;
                    case "p": output.Add(new JsonArray("p", reference, op[2]?.DeepClone(), op[3]?.DeepClone(), op[4]?.DeepClone())); break;
                    case "m": output.Add(new JsonArray("m", reference, op[2]?.DeepClone())); break;
                    default: throw new ChordTypeError("unknown op verb");
                }
                _previous = key;
            }
            return output;
        }
    }

    public sealed class Decoder
    {
        private readonly Dictionary<int, JsonArray> _paths = new();

        public JsonArray Decode(JsonArray wire)
        {
            JsonArray? previous = null;
            var output = new JsonArray();
            foreach (var opNode in wire)
            {
                AssertValidWireOp(opNode);
                var op = (JsonArray)opNode!;
                var verb = op[0]!.GetValue<string>();
                if (verb == "#")
                {
                    AssertSafePath(op[2]);
                    _paths[(int)IntValue(op[1])] = (JsonArray)((JsonArray)op[2]!).DeepClone();
                    continue;
                }
                if (verb == "r")
                {
                    output.Add(op.DeepClone());
                    _paths.Clear();
                    previous = null;
                    continue;
                }
                var isShort = (verb == "d" && op.Count == 1) || (verb != "d" && verb != "p" && op.Count == 2) || (verb == "p" && op.Count == 4);
                JsonArray path;
                if (isShort)
                {
                    if (previous is null) throw new ChordPathError(new JsonArray());
                    path = previous;
                }
                else
                {
                    var reference = op[1];
                    if (IsIntSeg(reference, out var id))
                    {
                        if (!_paths.TryGetValue((int)id, out var resolved)) throw new ChordPathError(reference?.DeepClone());
                        path = resolved;
                    }
                    else path = (JsonArray)reference!;
                    previous = path;
                }
                if (verb != "p" && verb != "m" && path.Count == 0) throw new ChordPathError(path);
                switch (verb)
                {
                    case "s": output.Add(new JsonArray("s", path.DeepClone(), (isShort ? op[1] : op[2])?.DeepClone())); break;
                    case "d": output.Add(new JsonArray("d", path.DeepClone())); break;
                    case "a": output.Add(new JsonArray("a", path.DeepClone(), (isShort ? op[1] : op[2])?.DeepClone())); break;
                    case "t": output.Add(new JsonArray("t", path.DeepClone(), (isShort ? op[1] : op[2])?.DeepClone())); break;
                    case "p":
                    {
                        var i = isShort ? op[1] : op[2];
                        var r = isShort ? op[2] : op[3];
                        var items = isShort ? op[3] : op[4];
                        output.Add(new JsonArray("p", path.DeepClone(), i?.DeepClone(), r?.DeepClone(), items?.DeepClone()));
                        break;
                    }
                    case "m": output.Add(new JsonArray("m", path.DeepClone(), (isShort ? op[1] : op[2])?.DeepClone())); break;
                }
            }
            return output;
        }
    }

    public static Encoder NewEncoder() => new();
    public static Decoder NewDecoder() => new();
}

public sealed class ChordPendingOps
{
    private const int MaxPending = 10_000;
    private enum State { Empty, Batch, Folding, Replace }
    private State _state = State.Empty;
    private JsonArray _ops = new();
    private JsonArray? _received;
    private readonly Dictionary<string, int> _leaves = new(StringComparer.Ordinal);

    public JsonArray Push(JsonArray ops)
    {
        if (ops.Count == 0) return new JsonArray();
        if (ops[0] is JsonArray first && first.Count > 0 && first[0]?.GetValue<string>() == "r")
        {
            _state = State.Batch; _received = (JsonArray)ops.DeepClone();
            return new JsonArray();
        }
        if (_state == State.Replace) return new JsonArray();
        if (_state == State.Empty)
        {
            _state = State.Batch; _received = (JsonArray)ops.DeepClone();
            return new JsonArray();
        }
        if (_state == State.Batch)
        {
            var prior = (JsonArray)_received!.DeepClone();
            _received = null; _state = State.Folding; _ops = new JsonArray(); _leaves.Clear();
            if (_fold(prior)) _fold((JsonArray)ops.DeepClone());
            return new JsonArray();
        }
        _fold((JsonArray)ops.DeepClone());
        return new JsonArray();
    }

    private bool _fold(JsonArray ops)
    {
        foreach (var opNode in ops)
        {
            var op = (JsonArray)opNode!;
            var verb = op[0]!.GetValue<string>();
            var handled = false;
            if (verb == "r")
            {
                _ops.Clear(); _leaves.Clear();
            }
            else if (verb == "a")
            {
                if (MergeLeaf(op)) handled = true;
            }
            else if (verb == "s")
            {
                var val = op[2];
                var isPrim = val is null || val is JsonValue;
                if (isPrim) { if (MergeLeaf(op)) handled = true; }
                else if (_leaves.Count > 0) _leaves.Clear();
            }
            else
            {
                if (_leaves.Count > 0) _leaves.Clear();
            }
            if (!handled)
            {
                _ops.Add(op.DeepClone());
                if (_ops.Count > MaxPending)
                {
                    _state = State.Replace;
                    return false;
                }
            }
        }
        return true;
    }

    private bool MergeLeaf(JsonArray op)
    {
        var key = PiJson.Stringify(op[1]);
        if (_leaves.TryGetValue(key, out var at))
        {
            var previous = (JsonArray)_ops[at]!;
            var merged = Merge(previous, op);
            if (merged is not null) { _ops[at] = merged; return true; }
        }
        _leaves[key] = _ops.Count;
        return false;
    }

    private static JsonArray? Merge(JsonArray previous, JsonArray next)
    {
        if (next[0]!.GetValue<string>() == "s") return (JsonArray)next.DeepClone();
        if (previous[0]!.GetValue<string>() == "a")
            return new JsonArray("a", previous[1]?.DeepClone(), previous[2]!.GetValue<string>() + next[2]!.GetValue<string>());
        if (previous[2] is JsonValue pv && pv.TryGetValue<string>(out var ps))
            return new JsonArray("s", previous[1]?.DeepClone(), ps + next[2]!.GetValue<string>());
        return null;
    }

    public int Size => _state switch
    {
        State.Empty => 0,
        State.Replace => 1,
        State.Batch => _received!.Count,
        State.Folding => _ops.Count,
        _ => 0,
    };

    public JsonObject Take()
    {
        var state = _state;
        var received = _received;
        var ops = _ops;
        _state = State.Empty; _received = null; _ops = new JsonArray(); _leaves.Clear();
        if (state == State.Empty) return new JsonObject { ["kind"] = "ops", ["ops"] = new JsonArray() };
        if (state == State.Batch) return new JsonObject { ["kind"] = "ops", ["ops"] = (JsonArray)received!.DeepClone() };
        if (state == State.Folding) return new JsonObject { ["kind"] = "ops", ["ops"] = (JsonArray)ops.DeepClone() };
        return new JsonObject { ["kind"] = "replace" };
    }
}
