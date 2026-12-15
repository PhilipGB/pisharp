using System.Text;
using System.Text.Json.Nodes;
using PiSharp.Core.Chord;
using PiSharp.Core.Json;

static class ProbeChord
{
    private static string ErrorName(Exception ex) => ex switch
    {
        ChordTypeError => "TypeError",
        ChordUnsafePathError => "UnsafePathError",
        ChordPathError => "PathError",
        ChordError => "ChordError",
        ChordPluginError => "PluginError",
        InvalidOperationException => "Error",
        _ => ex.GetType().Name,
    };

    private static JsonObject RunTry(Func<JsonNode?> fn)
    {
        try { return new JsonObject { ["ok"] = true, ["value"] = fn() }; }
        catch (Exception ex) { return new JsonObject { ["ok"] = false, ["error"] = ex.Message, ["errorName"] = ErrorName(ex) }; }
    }

    private static JsonNode BuildSchema(JsonNode? spec) => spec?.DeepClone() ?? new JsonObject { ["type"] = "null" };
    private static JsonNode? ValueNode(object? v) => v switch
    {
        null => null,
        string str => JsonValue.Create(str),
        int i => JsonValue.Create(i),
        long l => JsonValue.Create(l),
        bool b => JsonValue.Create(b),
        _ => JsonValue.Create(v.ToString()),
    };

    private static JsonNode ContractValue(ChordContract c)
    {
        var names = new JsonObject
        {
            ["state"] = c.StateOrder.DeepClone(),
            ["methods"] = c.MethodOrder.DeepClone(),
            ["events"] = c.EventOrder.DeepClone(),
        };
        return new JsonObject
        {
            ["kind"] = c.Kind,
            ["name"] = c.Name,
            ["version"] = c.Version,
            ["fingerprint"] = c.Fingerprint,
            ["memberNames"] = names,
            ["ticksOf"] = c.Ticks.DeepClone(),
        };
    }

    public static JsonNode Run(JsonObject input)
    {
        var cases = new JsonArray();
        foreach (var c in (PiJson.Arr(input, "cases") ?? new JsonArray()).OfType<JsonObject>())
        {
            var name = PiJson.Str(c, "name") ?? "";
            var kind = PiJson.Str(c, "kind") ?? "";
            JsonObject result;
            if (kind == "schema")
            {
                var source = c["source"];
                var path = PiJson.Str(c, "path") ?? "x";
                result = RunTry(() =>
                {
                    var closed = PiJson.Bool(c, "closed") == true;
                    var snap = closed ? ChordSchemas.SnapshotArguments(source, path) : ChordSchemas.SnapshotSchema(source, path);
                    return new JsonObject { ["schema"] = snap.Schema.DeepClone(), ["normal"] = snap.Normal.DeepClone(), ["bytes"] = snap.Bytes };
                });
            }
            else if (kind == "schemaFp")
            {
                var source = c["source"];
                result = RunTry(() => JsonValue.Create(ChordHash.SchemaFingerprint(source!, PiJson.Str(c, "path") ?? "x")));
            }
            else if (kind == "contract")
            {
                var cname = PiJson.Str(c, "name") ?? "";
                var decl = (JsonObject)(PiJson.Obj(c, "declaration")?.DeepClone() ?? new JsonObject());
                if (PiJson.Str(c, "contractKind") != "local" && !decl.ContainsKey("hostAddress")) decl["hostAddress"] = "probe";
                result = RunTry(() => ContractValue(PiJson.Str(c, "contractKind") == "local" ? ChordDeclare.Local(cname, decl) : ChordDeclare.Remote(cname, decl)));
            }
            else if (kind == "error")
            {
                var op = PiJson.Str(c, "op") ?? "";
                result = RunTry(() =>
                {
                    if (op == "invalid")
                    {
                        var e = ChordError.Invalid(PiJson.Str(c, "reason") ?? "", PiJson.Str(c, "message") ?? "", c["details"]?.DeepClone());
                        var ro = new JsonObject
                        {
                            ["name"] = e.Name, ["isChordError"] = true, ["code"] = e.Code,
                            ["message"] = e.Message, ["json"] = e.ToJson(),
                        };
                        if (e.Reason is not null) ro["reason"] = e.Reason;
                        if (e.Details is not null) ro["details"] = e.Details.DeepClone();
                        return ro;
                    }
                    if (op == "forbidden")
                    {
                        var e = ChordError.Forbidden(PiJson.Str(c, "message") ?? "", c["details"]?.DeepClone());
                        var ro = new JsonObject
                        {
                            ["name"] = e.Name, ["isChordError"] = true, ["code"] = e.Code,
                            ["message"] = e.Message, ["json"] = e.ToJson(),
                        };
                        if (e.Reason is not null) ro["reason"] = e.Reason;
                        if (e.Details is not null) ro["details"] = e.Details.DeepClone();
                        return ro;
                    }
                    if (op == "plugin")
                    {
                        var e = new ChordPluginError(PiJson.Str(c, "code") ?? "", PiJson.Str(c, "message") ?? "", c["details"]?.DeepClone());
                        var ro = new JsonObject { ["name"] = "PluginError", ["isChordError"] = false, ["code"] = e.Code, ["message"] = e.Message };
                        if (e.Details is not null) ro["details"] = e.Details.DeepClone();
                        return ro;
                    }
                    if (op == "openFailure")
                    {
                        Exception thrown = PiJson.Str(c, "thrownKind") == "chord"
                            ? ChordError.Invalid(PiJson.Str(c, "reason") ?? "args", PiJson.Str(c, "message") ?? "")
                            : new InvalidOperationException(PiJson.Str(c, "message") ?? "");
                        var failure = ChordFailure.OpenFailure(thrown, PiJson.Str(c, "label") ?? "open");
                        return failure.ToJson();
                    }
                    throw new InvalidOperationException("unknown error op");
                });
            }
            else if (kind == "deltaApply")
            {
                var target = c["target"];
                var batches = (JsonArray)(c["batches"]?.DeepClone() ?? new JsonArray());
                result = RunTry(() => ChordDelta.ApplyImmutableBatches(target, batches));
            }
            else if (kind == "deltaMixed")
            {
                var target = c["target"]?.DeepClone();
                var ops = (JsonArray)(c["ops"]?.DeepClone() ?? new JsonArray());
                result = RunTry(() =>
                {
                    var applied = ChordDelta.Apply(target, ops);
                    return new JsonObject { ["target"] = target?.DeepClone(), ["result"] = applied?.DeepClone() };
                });
            }
            else if (kind == "deltaCodec")
            {
                var batches = (JsonArray)(c["batches"]?.DeepClone() ?? new JsonArray());
                result = RunTry(() =>
                {
                    var encoder = ChordDelta.NewEncoder();
                    var decoder = ChordDelta.NewDecoder();
                    var encoded = new JsonArray();
                    var decoded = new JsonArray();
                    foreach (var batch in batches)
                    {
                        var wire = encoder.Encode((JsonArray)batch!);
                        encoded.Add(wire.DeepClone());
                        decoded.Add(decoder.Decode(wire));
                    }
                    return new JsonObject { ["encoded"] = encoded, ["decoded"] = decoded };
                });
            }
            else if (kind == "pending")
            {
                result = RunTry(() =>
                {
                    var pending = new ChordPendingOps();
                    var timeline = new JsonArray();
                    foreach (var step in (PiJson.Arr(c, "steps") ?? new JsonArray()).OfType<JsonObject>())
                    {
                        if (step.ContainsKey("push"))
                        {
                            pending.Push((JsonArray)step["push"]!.DeepClone());
                            timeline.Add(new JsonObject { ["size"] = pending.Size });
                        }
                        else if (PiJson.Bool(step, "take") == true)
                        {
                            var take = pending.Take();
                            timeline.Add(new JsonObject { ["take"] = take, ["size"] = pending.Size });
                        }
                    }
                    return timeline;
                });
            }
            else if (kind == "output")
            {
                var op = PiJson.Str(c, "op") ?? "";
                result = RunTry(() =>
                {
                    if (op == "sanitize") return JsonValue.Create(ChordOutput.SanitizeOutput(PiJson.Str(c, "text") ?? ""));
                    if (op == "bytes") return JsonValue.Create(ChordOutput.Utf8ByteLength(PiJson.Str(c, "text") ?? ""));
                    if (op == "bound")
                    {
                        var l = PiJson.Obj(c, "limits")!;
                        var slice = ChordOutput.BoundOutput(PiJson.Str(c, "text") ?? "", new ChordOutputLimits((int)(PiJson.Long(l, "maxBytes") ?? 0), (int)(PiJson.Long(l, "maxLines") ?? 0), PiJson.Str(l, "retain") ?? "tail"));
                        return new JsonObject { ["text"] = slice.Text, ["bytes"] = slice.Bytes, ["droppedBytes"] = slice.DroppedBytes, ["droppedLines"] = slice.DroppedLines };
                    }
                    if (op == "buffer")
                    {
                        var l = PiJson.Obj(c, "limits")!;
                        var buffer = new ChordOutputBuffer(new ChordOutputLimits((int)(PiJson.Long(l, "maxBytes") ?? 0), (int)(PiJson.Long(l, "maxLines") ?? 0), PiJson.Str(l, "retain") ?? "tail"));
                        var stored = new JsonArray();
                        foreach (var chunk in (PiJson.Arr(c, "chunks") ?? new JsonArray()).OfType<JsonObject>())
                        {
                            ChordOutputSkip? skip = null;
                            if (PiJson.Obj(chunk, "skip") is { } so)
                                skip = new ChordOutputSkip((int)(PiJson.Long(so, "bytes") ?? 0), (int)(PiJson.Long(so, "newlines") ?? 0), PiJson.Bool(so, "endsWithNewline") == true);
                            bool accepted;
                            if (PiJson.Str(chunk, "base64") is { } b64) accepted = buffer.Push(Convert.FromBase64String(b64), skip);
                            else accepted = buffer.Push(PiJson.Str(chunk, "text") ?? "", skip);
                            stored.Add(new JsonObject { ["accepted"] = accepted, ["storedBytes"] = buffer.StoredBytes });
                        }
                        if (PiJson.Bool(c, "end") == true) buffer.End();
                        var snap = buffer.Snapshot();
                        return new JsonObject
                        {
                            ["stored"] = stored,
                            ["text"] = snap.Text, ["droppedBytes"] = snap.DroppedBytes, ["droppedLines"] = snap.DroppedLines,
                        };
                    }
                    throw new InvalidOperationException("unknown output op");
                });
            }
            else if (kind == "context")
            {
                result = RunTry(() =>
                {
                    var key = ChordContexts.CreateContextKey(PiJson.Str(c, "description") ?? "k");
                    var key2 = ChordContexts.CreateContextKey("other");
                    var ctx = ChordContexts.WithContextValue(key, PiJson.Str(c, "value") ?? "", ChordContexts.Background);
                    var nested = ChordContexts.WithContextValue(key2, 42, ctx);
                    var noAbort = ChordContexts.WithoutAbortSignal(ctx);
                    var (cancelCtx, cancel) = ChordContexts.WithCancel(ctx);
                    var before = cancelCtx.IsAborted;
                    cancel(null);
                    var after = cancelCtx.IsAborted;
                    return new JsonObject
                    {
                        ["background"] = ChordContexts.Background.ToString(),
                        ["todo"] = ChordContexts.Todo.ToString(),
                        ["ctx"] = ctx.ToString(),
                        ["nested"] = nested.ToString(),
                        ["value"] = ValueNode(ctx.Value(key)),
                        ["nestedOuter"] = ValueNode(nested.Value(key)),
                        ["nestedInner"] = ValueNode(nested.Value(key2)),
                        ["missing"] = ctx.Value(ChordContexts.CreateContextKey("missing")) is null,
                        ["noAbort"] = noAbort.ToString(),
                        ["cancelBefore"] = before,
                        ["cancelAfter"] = after,
                    };
                });
            }
            else if (kind == "surface")
            {
                var op = PiJson.Str(c, "op") ?? "";
                result = RunTry(() =>
                {
                    if (op == "locale")
                    {
                        var offered = (PiJson.Arr(c, "offered") ?? new JsonArray()).Select(x => x!.GetValue<string>()).ToList();
                        var preferred = (PiJson.Arr(c, "preferred") ?? new JsonArray()).Select(x => x!.GetValue<string>()).ToList();
                        var pick = c.ContainsKey("pick") && c["pick"] is not null ? PiJson.Str(c, "pick") : null;
                        var lr = new JsonObject { ["resolved"] = ChordSurfaces.ResolveLocale(pick, preferred, offered) };
                        if (ChordSurfaces.CanonicalLocale(PiJson.Str(c, "tag")) is { } canon) lr["canonical"] = canon;
                        if (PiJson.Str(c, "directionTag") is { } dt) lr["direction"] = ChordSurfaces.DirectionOf(ChordSurfaces.CanonicalLocale(dt) ?? dt);
                        if (ChordSurfaces.MatchLocale(preferred, offered) is { } matched) lr["matched"] = matched;
                        return lr;
                    }
                    if (op == "theme")
                    {
                        var result = new JsonObject();
                        if (c["themes"] is JsonArray themes)
                        {
                            var active = ChordSurfaces.ActiveTheme(themes, PiJson.Obj(c, "pick") ?? new JsonObject(), PiJson.Str(c, "mode") ?? "dark");
                            result["active"] = active.DeepClone();
                            result["variables"] = ChordSurfaces.ThemeVariables(active);
                        }
                        if (PiJson.Obj(c, "theme") is { } theme && PiJson.Arr(c, "colors") is { } colors)
                        {
                            var arr = new JsonArray();
                            foreach (var spec in colors.OfType<JsonObject>())
                                arr.Add(ChordSurfaces.TerminalColor(theme, PiJson.Str(spec, "role") ?? "", PiJson.Str(spec, "depth") ?? "truecolor", PiJson.Str(spec, "layer") ?? "fg"));
                            result["colors"] = arr;
                        }
                        return result;
                    }
                    if (op == "format")
                    {
                        var locale = PiJson.Str(c, "locale");
                        return new JsonObject
                        {
                            ["number"] = ChordSurfaces.FormatNumber(PiJson.Double(c, "number") ?? 0, locale),
                            ["time"] = ChordSurfaces.FormatTime(PiJson.Str(c, "time") ?? "0", locale),
                        };
                    }
                    throw new InvalidOperationException("unknown surface op");
                });
            }
            else result = new JsonObject { ["ok"] = false, ["error"] = "unknown kind", ["errorName"] = "Error" };
            result["name"] = name;
            cases.Add(result);
        }
        return new JsonObject { ["cases"] = cases };
    }
}
