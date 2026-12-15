using System.Text;
using System.Text.Json.Nodes;
using PiSharp.Core.Json;
using PiSharp.Core.Terminal;
using PiSharp.Tui;

static class ProbeTui
{
    private sealed class FakeProbeTui : ITui
    {
        private readonly TuiBase _inner;
        public FakeProbeTui(ITerminal terminal)
        {
            _inner = new TuiMainScreen(terminal, false);
        }
        public string Mode => _inner.Mode;
        public List<IComponent> Children => _inner.Children;
        public ITerminal Terminal => _inner.Terminal;
        public int FullRedraws => _inner.FullRedraws;
        public IReadOnlyList<string> Render(int width) => _inner.Render(width);
        public void Invalidate() => _inner.Invalidate();
        public void HandleInput(string data) { }
        public void HandleMouse(TuiMouseEvent ev) { }
        public void AddChild(IComponent component) => _inner.AddChild(component);
        public void RemoveChild(IComponent component) => _inner.RemoveChild(component);
        public void Clear() => _inner.Clear();
        public bool GetShowHardwareCursor() => _inner.GetShowHardwareCursor();
        public void SetShowHardwareCursor(bool enabled) => _inner.SetShowHardwareCursor(enabled);
        public bool GetClearOnShrink() => _inner.GetClearOnShrink();
        public void SetClearOnShrink(bool enabled) => _inner.SetClearOnShrink(enabled);
        public void SetFocus(IComponent? component) => _inner.SetFocus(component);
        public IComponent? GetFocusedComponent() => _inner.GetFocusedComponent();
        public OverlayHandle ShowOverlay(IComponent component, OverlayOptions? options = null) => _inner.ShowOverlay(component, options);
        public void HideOverlay() => _inner.HideOverlay();
        public bool HasOverlay() => _inner.HasOverlay();
        public void Start() => _inner.Start();
        public void Stop(TuiStopOptions? options = null) => _inner.Stop(options);
        public void RenderNow(bool force = false) => _inner.RenderNow(force);
        public void InjectInput(string data) => _inner.InjectInput(data);
        public void RequestRender(bool force = false) => _inner.RequestRender(force);
        public Action AddInputListener(Func<string, TuiInputListenerResult?> listener) => _inner.AddInputListener(listener);
        public void RemoveInputListener(Func<string, TuiInputListenerResult?> listener) => _inner.RemoveInputListener(listener);
    }

    private sealed class FakeTerminal : ITerminal
    {
        public int Columns { get; set; }
        public int Rows { get; set; }
        public bool KittyProtocolActive => false;
        public List<JsonObject> Writes { get; } = new();
        private Action<string>? _onInput;
        private Action? _onResize;
        public FakeTerminal(int columns, int rows) { Columns = columns; Rows = rows; }
        public void Start(Action<string> onInput, Action onResize) { _onInput = onInput; _onResize = onResize; Writes.Add(new JsonObject { ["op"] = "start" }); }
        public void Stop() => Writes.Add(new JsonObject { ["op"] = "stop" });
        public void Write(string data) => Writes.Add(new JsonObject { ["op"] = "write", ["data"] = data });
        public void MoveBy(int lines) => Writes.Add(new JsonObject { ["op"] = "moveBy", ["lines"] = lines });
        public void HideCursor() => Writes.Add(new JsonObject { ["op"] = "hideCursor" });
        public void ShowCursor() => Writes.Add(new JsonObject { ["op"] = "showCursor" });
        public void ClearLine() => Writes.Add(new JsonObject { ["op"] = "clearLine" });
        public void ClearFromCursor() => Writes.Add(new JsonObject { ["op"] = "clearFromCursor" });
        public void ClearScreen() => Writes.Add(new JsonObject { ["op"] = "clearScreen" });
        public void SetTitle(string title) => Writes.Add(new JsonObject { ["op"] = "setTitle", ["title"] = title });
        public void SetProgress(bool active) => Writes.Add(new JsonObject { ["op"] = "setProgress", ["active"] = active });
        public void SetProgramStatus(string status) => Writes.Add(new JsonObject { ["op"] = "setProgramStatus", ["status"] = status });
        public void Resize(int c, int r) { Columns = c; Rows = r; _onResize?.Invoke(); }
        public void EmitInput(string data) => _onInput?.Invoke(data);
        public Task DrainInput(int maxMs = 1000, int idleMs = 50) => Task.CompletedTask;
    }

    private static int? Int(JsonObject o, string key)
    {
        if (o[key] is JsonValue v)
        {
            if (v.TryGetValue<int>(out var i)) return i;
            if (v.TryGetValue<double>(out var d)) return (int)d;
        }
        return null;
    }

    private static JsonArray Lines(IEnumerable<string> lines) => new(lines.Select(l => (JsonNode?)JsonValue.Create(l)).ToArray());

    private static OverlayOptions? ParseOverlayOptions(JsonObject? o)
    {
        if (o is null) return null;
        var opt = new OverlayOptions();
        if (o["anchor"] is JsonValue av && av.TryGetValue<string>(out var anchor)) opt.Anchor = anchor;
        if (o["width"] is JsonValue wv && wv.TryGetValue<int>(out var width)) opt.Width = width;
        if (o["maxHeight"] is JsonValue mhv && mhv.TryGetValue<int>(out var mh)) opt.MaxHeight = mh;
        if (o["minWidth"] is JsonValue minw && minw.TryGetValue<int>(out var mnw)) opt.MinWidth = mnw;
        if (o["row"] is JsonValue rv && rv.TryGetValue<int>(out var row)) opt.Row = row;
        if (o["col"] is JsonValue cv && cv.TryGetValue<int>(out var col)) opt.Col = col;
        if (o["offsetX"] is JsonValue ox && ox.TryGetValue<int>(out var oxv)) opt.OffsetX = oxv;
        if (o["offsetY"] is JsonValue oy && oy.TryGetValue<int>(out var oyv)) opt.OffsetY = oyv;
        if (o["margin"] is JsonValue mv && mv.TryGetValue<int>(out var margin)) opt.MarginAll = margin;
        if (o["margin"] is JsonObject mo)
        {
            if (mo["top"] is JsonValue t && t.TryGetValue<int>(out var tv)) opt.MarginTop = tv;
            if (mo["right"] is JsonValue r2 && r2.TryGetValue<int>(out var r2v)) opt.MarginRight = r2v;
            if (mo["bottom"] is JsonValue b && b.TryGetValue<int>(out var bv)) opt.MarginBottom = bv;
            if (mo["left"] is JsonValue l && l.TryGetValue<int>(out var lv)) opt.MarginLeft = lv;
        }
        return opt;
    }

    public static JsonNode Run(JsonObject input)
    {
        TerminalImage.SetCapabilities(new TerminalCapabilities { Images = null, TrueColor = false, Hyperlinks = false });
        var results = new JsonArray();
        foreach (var opNode in (input["ops"] as JsonArray ?? new JsonArray()).OfType<JsonObject>())
        {
            var name = PiJson.Str(opNode, "name") ?? "";
            var kind = PiJson.Str(opNode, "op");
            var result = new JsonObject { ["name"] = name };
            if (kind == "utils") result["cases"] = RunUtils(opNode);
            else if (kind == "keys") result["matches"] = RunKeys(opNode);
            else if (kind == "main-screen") FillMainScreen(result, opNode);
            else if (kind == "alt-screen") FillAltScreen(result, opNode);
            else if (kind == "components") result["output"] = RunComponents(opNode);
            else throw new InvalidOperationException($"unknown tui op {kind}");
            results.Add(result);
        }
        return new JsonObject { ["results"] = results };
    }

    private static JsonArray RunUtils(JsonObject opNode)
    {
        var cases = new JsonArray();
        foreach (var c in (opNode["cases"] as JsonArray ?? new JsonArray()).OfType<JsonObject>())
        {
            var cname = PiJson.Str(c, "name");
            var cop = PiJson.Str(c, "op");
            JsonNode? value;
            var text = PiJson.Str(c, "text") ?? "";
            switch (cop)
            {
                case "visibleWidth": value = JsonValue.Create(AnsiWidth.VisibleWidth(text)); break;
                case "strip": value = JsonValue.Create(AnsiWidth.StripTerminalSequences(text)); break;
                case "replaceControl": value = JsonValue.Create(AnsiWidth.ReplaceControlCharacters(text)); break;
                case "truncate":
                    value = JsonValue.Create(AnsiWidth.TruncateToWidth(text, Int(c, "maxWidth") ?? 0, PiJson.Str(c, "ellipsis") ?? "...", c["pad"]?.GetValue<bool>() == true)); break;
                case "slice":
                    value = JsonValue.Create(AnsiWidth.SliceByColumn(PiJson.Str(c, "line") ?? "", Int(c, "startCol") ?? 0, Int(c, "length") ?? 0, c["strict"]?.GetValue<bool>() == true)); break;
                case "wrap":
                    value = Lines(AnsiWidth.WrapTextWithAnsi(text, Int(c, "width") ?? 0)); break;
                case "composite":
                    value = JsonValue.Create(AnsiWidth.CompositeTuiLine(PiJson.Str(c, "baseLine") ?? "", PiJson.Str(c, "overlayLine") ?? "", Int(c, "startCol") ?? 0, Int(c, "overlayWidth") ?? 0, Int(c, "totalWidth") ?? 0)); break;
                case "getOsc8":
                    value = PiJson.Str(c, "op") == "getOsc8" ? GetOsc8LinkAtColumn(PiJson.Str(c, "line") ?? "", Int(c, "column") ?? 0) : null;
                    break;
                default: value = null; break;
            }
            cases.Add(new JsonObject { ["name"] = cname, ["value"] = value });
        }
        return cases;
    }

    private static string? GetOsc8LinkAtColumn(string line, int column)
    {
        string? active = null;
        var currentCol = 0;
        var i = 0;
        while (i < line.Length)
        {
            var ansi = AnsiWidth.ExtractAnsiCode(line, i);
            if (ansi is not null)
            {
                var m = System.Text.RegularExpressions.Regex.Match(ansi.Code, @"^\x1b\]8;[^;]*;([^\x07\x1b]*)(?:\x07|\x1b\\)$");
                if (m.Success) active = m.Groups[1].Value.Length == 0 ? null : m.Groups[1].Value;
                i += ansi.Length;
                continue;
            }
            var textEnd = i;
            while (textEnd < line.Length && AnsiWidth.ExtractAnsiCode(line, textEnd) is null) textEnd++;
            foreach (var seg in AnsiWidth.Graphemes(line[i..textEnd]))
            {
                var w = seg == "\t" ? 3 : AnsiWidth.GraphemeWidth(seg);
                if (column >= currentCol && column < currentCol + w) return active;
                currentCol += w;
            }
            i = textEnd;
        }
        return null;
    }

    private static JsonArray RunKeys(JsonObject opNode)
    {
        var arr = new JsonArray();
        foreach (var c in (opNode["cases"] as JsonArray ?? new JsonArray()).OfType<JsonObject>())
            arr.Add(TuiKeyParser.MatchesKey(PiJson.Str(c, "data") ?? "", PiJson.Str(c, "keyId") ?? ""));
        return arr;
    }

    private static void FillMainScreen(JsonObject result, JsonObject opNode)
    {
        var cols = Int(opNode, "columns") ?? 40;
        var rows = Int(opNode, "rows") ?? 8;
        var term = new FakeTerminal(cols, rows);
        var tui = new TuiMainScreen(term, opNode["showHardwareCursor"]?.GetValue<bool>() == true);
        var first = new Text(PiJson.Str(opNode, "initialText") ?? "", 0, 0);
        tui.Start();
        tui.AddChild(first);
        tui.RenderNow(true);
        var snapshots = new JsonArray();
        void Snap(string label) => snapshots.Add(new JsonObject
        {
            ["label"] = label, ["lines"] = Lines(tui.Render(term.Columns)), ["fullRedraws"] = tui.FullRedraws,
            ["focusedIsNull"] = tui.GetFocusedComponent() is null,
        });
        Snap("initial");
        foreach (var step in (opNode["steps"] as JsonArray ?? new JsonArray()).OfType<JsonObject>())
        {
            var sop = PiJson.Str(step, "op");
            if (sop == "setText") { first.SetText(PiJson.Str(step, "text") ?? ""); tui.RenderNow(); }
            else if (sop == "addText") { tui.AddChild(new Text(PiJson.Str(step, "text") ?? "", 0, 0)); tui.RenderNow(); }
            else if (sop == "addSpacer") { tui.AddChild(new Spacer(Int(step, "lines") ?? 1)); tui.RenderNow(); }
            else if (sop == "removeLast") { tui.RemoveChild(tui.Children[^1]); tui.RenderNow(); }
            else if (sop == "clearChildren") { tui.Clear(); tui.RenderNow(); }
            else if (sop == "resize") { term.Resize(Int(step, "columns") ?? cols, Int(step, "rows") ?? rows); tui.RenderNow(); }
            else if (sop == "clearOnShrink") tui.SetClearOnShrink(step["enabled"]?.GetValue<bool>() == true);
            else if (sop == "overlay")
            {
                var overlay = new Text(PiJson.Str(step, "text") ?? "", 0, 0);
                var handle = tui.ShowOverlay(overlay, ParseOverlayOptions(step["options"] as JsonObject));
                tui.RenderNow();
                var bounds = handle.GetBounds();
                snapshots.Add(new JsonObject
                {
                    ["label"] = (PiJson.Str(step, "label") ?? "overlay") + ":bounds",
                    ["bounds"] = bounds is null ? null : new JsonObject { ["row"] = bounds.Row, ["col"] = bounds.Col, ["width"] = bounds.Width, ["height"] = bounds.Height },
                });
                if (step["hide"]?.GetValue<bool>() == true) { handle.Hide(); tui.RenderNow(); }
            }
            else if (sop == "focusInput")
            {
                var input = new Input(PiJson.Str(step, "prompt") ?? "> ");
                tui.AddChild(input);
                tui.SetFocus(input);
                tui.RenderNow();
                tui.SetShowHardwareCursor(step["hardwareCursor"]?.GetValue<bool>() == true);
                if (step["hardwareCursor"]?.GetValue<bool>() == true) tui.RenderNow();
            }
            else if (sop == "input") term.EmitInput(PiJson.Str(step, "data") ?? "");
            Snap(PiJson.Str(step, "label") ?? sop ?? "");
        }
        var finalLines = Lines(tui.Render(term.Columns));
        tui.Stop(new TuiStopOptions { PreserveScreen = opNode["preserveScreen"]?.GetValue<bool>() == true });
        result["writes"] = new JsonArray(term.Writes.Select(w => (JsonNode?)w.DeepClone()).ToArray());
        result["snapshots"] = snapshots;
        result["finalLines"] = finalLines;
        result["fullRedraws"] = tui.FullRedraws;
    }

    private static void FillAltScreen(JsonObject result, JsonObject opNode)
    {
        var cols = Int(opNode, "columns") ?? 30;
        var rows = Int(opNode, "rows") ?? 6;
        var term = new FakeTerminal(cols, rows);
        var options = opNode["options"] as JsonObject;
        var wheelLines = options is not null && options["wheelScrollLines"] is JsonValue wv && wv.TryGetValue<int>(out var wl) ? wl : 1;
        var mouse = options?["mouse"]?.GetValue<bool>() ?? true;
        var tui = new TuiAltScreen(term, opNode["showHardwareCursor"]?.GetValue<bool>() == true, wheelLines, mouse);
        tui.Start();
        var initial = PiJson.Str(opNode, "initialText");
        if (!string.IsNullOrEmpty(initial)) tui.AddChild(new Text(initial, 0, 0));
        tui.RenderNow(true);
        var snapshots = new JsonArray();
        void Snap(string label) => snapshots.Add(new JsonObject
        {
            ["label"] = label, ["viewportTop"] = tui.ViewportTop, ["following"] = tui.IsFollowingOutput,
            ["lines"] = Lines(tui.Render(term.Columns)), ["screen"] = Lines(tui.GetScreenLines()),
        });
        Snap("initial");
        foreach (var step in (opNode["steps"] as JsonArray ?? new JsonArray()).OfType<JsonObject>())
        {
            var sop = PiJson.Str(step, "op");
            if (sop == "addText") { tui.AddChild(new Text(PiJson.Str(step, "text") ?? "", 0, 0)); tui.RenderNow(); }
            else if (sop == "addLines")
            {
                var count = Int(step, "count") ?? 0;
                var prefix = PiJson.Str(step, "prefix") ?? "";
                var text = string.Join("\n", Enumerable.Range(0, count).Select(i => prefix + i));
                tui.AddChild(new Text(text, 0, 0)); tui.RenderNow();
            }
            else if (sop == "input") { term.EmitInput(PiJson.Str(step, "data") ?? ""); tui.RenderNow(); }
            else if (sop == "resize") { term.Resize(Int(step, "columns") ?? cols, Int(step, "rows") ?? rows); tui.RenderNow(); }
            Snap(PiJson.Str(step, "label") ?? sop ?? "");
        }
        var document = Lines(tui.Render(term.Columns));
        tui.Stop(new TuiStopOptions { PreserveScreen = opNode["preserveScreen"]?.GetValue<bool>() == true });
        result["writes"] = new JsonArray(term.Writes.Select(w => (JsonNode?)w.DeepClone()).ToArray());
        result["snapshots"] = snapshots;
        result["document"] = document;
        result["fullRedraws"] = tui.FullRedraws;
    }

    private static JsonObject RunComponents(JsonObject opNode)
    {
        var outObj = new JsonObject();
        foreach (var c in (opNode["cases"] as JsonArray ?? new JsonArray()).OfType<JsonObject>())
        {
            var cname = PiJson.Str(c, "name") ?? "";
            var kind = PiJson.Str(c, "kind");
            var width = Int(c, "width") ?? 40;
            switch (kind)
            {
                case "text":
                {
                    var t = new Text(PiJson.Str(c, "text") ?? "", Int(c, "paddingX") ?? 1, Int(c, "paddingY") ?? 1, c["bg"]?.GetValue<bool>() == true ? s => $"[{s}]" : null);
                    outObj[cname] = new JsonObject { ["lines"] = Lines(t.Render(width)) };
                    break;
                }
                case "truncated":
                {
                    var t = new TruncatedText(PiJson.Str(c, "text") ?? "", Int(c, "paddingX") ?? 0, Int(c, "paddingY") ?? 0);
                    outObj[cname] = new JsonObject { ["lines"] = Lines(t.Render(width)) };
                    break;
                }
                case "spacer":
                    outObj[cname] = new JsonObject { ["lines"] = Lines(new Spacer(Int(c, "lines") ?? 1).Render(width)) };
                    break;
                case "box":
                {
                    var b = new Box(Int(c, "paddingX") ?? 1, Int(c, "paddingY") ?? 1, c["bg"]?.GetValue<bool>() == true ? s => $"[{s}]" : null);
                    b.AddChild(new Text(PiJson.Str(c, "text") ?? "", 0, 0));
                    outObj[cname] = new JsonObject { ["lines"] = Lines(b.Render(width)) };
                    break;
                }
                case "stacks":
                {
                    var t1 = new Text(PiJson.Str(c, "a") ?? "A", 0, 0);
                    var t2 = new Text(PiJson.Str(c, "b") ?? "B", 0, 0);
                    var t3 = new Text(PiJson.Str(c, "c") ?? "C", 0, 0);
                    var v = new VStack(new IComponent[] { t1, t2, t3 }, Int(c, "gap") ?? 0);
                    v.AddChild(t2, new StackEntryOptions { Basis = Int(c, "basis") ?? 1 });
                    // reorder entries manually by using constructor alternatives
                    var v2 = new VStack(null, Int(c, "gap") ?? 0);
                    v2.AddChild(t1); v2.AddChild(t2, new StackEntryOptions { Basis = Int(c, "basis") ?? 1 }); v2.AddChild(t3);
                    var h = new HStack(null, Int(c, "hgap") ?? 1, PiJson.Str(c, "halign") ?? "start");
                    h.AddChild(new Text(PiJson.Str(c, "ha") ?? "AA", 0, 0));
                    h.AddChild(new Text(PiJson.Str(c, "hb") ?? "BB\nCC", 0, 0));
                    outObj[cname] = new JsonObject { ["v"] = Lines(v2.Render(width)), ["h"] = Lines(h.Render(Int(c, "hwidth") ?? 20)) };
                    break;
                }
                case "input":
                    outObj[cname] = RunInputCase(c, width);
                    break;
                case "select":
                    outObj[cname] = RunSelectCase(c, width);
                    break;
                case "settings":
                    outObj[cname] = RunSettingsCase(c, width);
                    break;
                case "loader":
                    outObj[cname] = RunLoaderCase(c, width);
                    break;
                case "scroll-view":
                    outObj[cname] = RunScrollViewCase(c, width);
                    break;
                case "markdown":
                    outObj[cname] = RunMarkdownCase(c, width);
                    break;
                case "editor":
                {
                    var term = new FakeTerminal(80, 24);
                    var fakeTui = new FakeProbeTui(term);
                    var editor = new Editor(fakeTui, s => $"<{s}>", Int(c, "paddingX") ?? 0);
                    var events = new JsonArray();
                    editor.OnSubmit = v => events.Add(new JsonObject { ["submit"] = v });
                    editor.OnChange = v => events.Add(new JsonObject { ["change"] = v });
                    var frames = new JsonArray();
                    var ew = Int(c, "width") ?? 30;
                    void SnapEditor(string label)
                    {
                        var cur = editor.GetCursor();
                        frames.Add(new JsonObject
                        {
                            ["label"] = label, ["lines"] = Lines(editor.Render(ew)), ["text"] = editor.GetText(),
                            ["cursor"] = new JsonObject { ["line"] = cur.Line, ["col"] = cur.Col },
                        });
                    }
                    SnapEditor("start");
                    foreach (var a in (c["actions"] as JsonArray ?? new JsonArray()).OfType<JsonObject>())
                    {
                        var op = PiJson.Str(a, "op");
                        if (op == "input") editor.HandleInput(PiJson.Str(a, "data") ?? "");
                        else if (op == "setText") editor.SetText(PiJson.Str(a, "text") ?? "");
                        else if (op == "focus") editor.Focused = a["focused"]?.GetValue<bool>() == true;
                        else if (op == "addHistory") editor.AddToHistory(PiJson.Str(a, "text") ?? "");
                        SnapEditor(PiJson.Str(a, "label") ?? op ?? "");
                    }
                    outObj[cname] = new JsonObject { ["frames"] = frames, ["events"] = events };
                    break;
                }
                case "image":
                {
                    var img = new ImageComponent(PiJson.Str(c, "data") ?? "AAAA", PiJson.Str(c, "mimeType") ?? "image/png", s => $"[{s}]", filename: PiJson.Str(c, "filename"));
                    outObj[cname] = new JsonObject { ["lines"] = Lines(img.Render(width)) };
                    break;
                }
            }
        }
        return outObj;
    }

    private static JsonObject RunInputCase(JsonObject c, int width)
    {
        var placeholder = PiJson.Str(c, "placeholder");
        var input = new Input(PiJson.Str(c, "prompt") ?? "> ", placeholder ?? "", placeholder is not null ? s => $"<{s}>" : null);
        var events = new JsonArray();
        input.OnSubmit = v => events.Add(new JsonObject { ["submit"] = v });
        input.OnEscape = () => events.Add(new JsonObject { ["escape"] = true });
        var frames = new JsonArray();
        void Snap(string label) => frames.Add(new JsonObject { ["label"] = label, ["lines"] = Lines(input.Render(width)), ["value"] = input.GetValue() });
        Snap("start");
        foreach (var a in (c["actions"] as JsonArray ?? new JsonArray()).OfType<JsonObject>())
        {
            var op = PiJson.Str(a, "op");
            if (op == "input") input.HandleInput(PiJson.Str(a, "data") ?? "");
            else if (op == "focus") input.Focused = a["focused"]?.GetValue<bool>() == true;
            else if (op == "setValue") input.SetValue(PiJson.Str(a, "value") ?? "");
            Snap(PiJson.Str(a, "label") ?? op ?? "");
        }
        return new JsonObject { ["frames"] = frames, ["events"] = events };
    }

    private static JsonObject RunSelectCase(JsonObject c, int width)
    {
        var events = new JsonArray();
        var items = new List<SelectItem>();
        foreach (var i in (c["items"] as JsonArray ?? new JsonArray()).OfType<JsonObject>())
            items.Add(new SelectItem { Value = PiJson.Str(i, "value") ?? "", Label = PiJson.Str(i, "label") ?? "", Description = PiJson.Str(i, "description") });
        var theme = new SelectListTheme
        {
            SelectedPrefix = s => $"<{s}>", SelectedText = s => $"[{s}]", Description = s => $"({s})",
            ScrollInfo = s => $"{{{s}}}", NoMatch = s => $"!{s}!",
        };
        var list = new SelectList(items, Int(c, "maxVisible") ?? 3, theme);
        list.OnSelect = i => events.Add(new JsonObject { ["select"] = i.Value });
        list.OnCancel = () => events.Add(new JsonObject { ["cancel"] = true });
        list.OnSelectionChange = i => events.Add(new JsonObject { ["changed"] = i.Value });
        var frames = new JsonArray();
        void Snap(string label) => frames.Add(new JsonObject { ["label"] = label, ["lines"] = Lines(list.Render(width)), ["selected"] = list.GetSelectedItem()?.Value });
        Snap("start");
        foreach (var a in (c["actions"] as JsonArray ?? new JsonArray()).OfType<JsonObject>())
        {
            var op = PiJson.Str(a, "op");
            if (op == "input") list.HandleInput(PiJson.Str(a, "data") ?? "");
            else if (op == "filter") list.SetFilter(PiJson.Str(a, "filter") ?? "");
            else if (op == "selectIndex") list.SetSelectedIndex(Int(a, "index") ?? 0);
            Snap(PiJson.Str(a, "label") ?? op ?? "");
        }
        return new JsonObject { ["frames"] = frames, ["events"] = events };
    }

    private static JsonObject RunSettingsCase(JsonObject c, int width)
    {
        var events = new JsonArray();
        var items = new List<SettingItem>();
        foreach (var i in (c["items"] as JsonArray ?? new JsonArray()).OfType<JsonObject>())
        {
            var vals = (i["values"] as JsonArray)?.Select(v => v?.GetValue<string>() ?? "").ToArray();
            items.Add(new SettingItem { Id = PiJson.Str(i, "id") ?? "", Label = PiJson.Str(i, "label") ?? "", Description = PiJson.Str(i, "description"), CurrentValue = PiJson.Str(i, "currentValue") ?? "", Values = vals });
        }
        var theme = new SettingsListTheme
        {
            Cursor = "> ", Label = (s, sel) => sel ? $"[{s}]" : s, Value = (s, sel) => sel ? $"({s})" : s,
            Description = s => $"{{{s}}}", Hint = s => $"({s})",
        };
        var list = new SettingsList(items, Int(c, "maxVisible") ?? 3, theme, (id, v) => events.Add(new JsonObject { ["change"] = id, ["value"] = v }), () => events.Add(new JsonObject { ["cancel"] = true }), c["search"]?.GetValue<bool>() == true);
        var frames = new JsonArray();
        void Snap(string label) => frames.Add(new JsonObject { ["label"] = label, ["lines"] = Lines(list.Render(width)) });
        Snap("start");
        foreach (var a in (c["actions"] as JsonArray ?? new JsonArray()).OfType<JsonObject>())
        {
            var op = PiJson.Str(a, "op");
            if (op == "input") list.HandleInput(PiJson.Str(a, "data") ?? "");
            else if (op == "select") list.SelectItem(PiJson.Str(a, "id") ?? "");
            else if (op == "update") list.UpdateValue(PiJson.Str(a, "id") ?? "", PiJson.Str(a, "value") ?? "");
            Snap(PiJson.Str(a, "label") ?? op ?? "");
        }
        return new JsonObject { ["frames"] = frames, ["events"] = events };
    }

    private static JsonObject RunLoaderCase(JsonObject c, int width)
    {
        var term = new FakeTerminal(20, 6);
        var frames = new JsonArray();
        var altFrames = (c["altFrames"] as JsonArray)?.Select(f => f?.GetValue<string>() ?? "").ToList();
        if (altFrames is not null && altFrames.Count > 0)
        {
            // Reference Loader supports frame animation; render initial configured frame.
        }
        var loader = new Loader(null, s => $"<{s}>", s => $"[{s}]", PiJson.Str(c, "message") ?? "Loading", new[] { "X" });
        frames.Add(new JsonObject { ["label"] = "start", ["lines"] = Lines(loader.Render(width)) });
        var setMessage = PiJson.Str(c, "setMessage");
        if (setMessage is not null) { loader.SetMessage(setMessage); frames.Add(new JsonObject { ["label"] = "message", ["lines"] = Lines(loader.Render(width)) }); }
        var canc = new CancellableLoader(null, s => s, s => s, "Working", new[] { "X" });
        var abortedEvent = false;
        canc.OnAbort = () => abortedEvent = true;
        canc.HandleInput(PiJson.Str(c, "cancelKey") ?? "\x1b");
        return new JsonObject { ["frames"] = frames, ["aborted"] = canc.Aborted, ["onAbortCalled"] = abortedEvent };
    }

    private static JsonObject RunScrollViewCase(JsonObject c, int width)
    {
        var lines = Int(c, "lines") ?? 10;
        var text = new Text(string.Join("\n", Enumerable.Range(0, lines).Select(i => $"L{i}")), 0, 0);
        var sv = new ScrollView(text, followEnd: PiJson.Str(c, "follow") == "end", scrollbar: PiJson.Str(c, "scrollbar") ?? "hidden");
        var frames = new JsonArray();
        sv.UpdateLayout(Int(c, "contentHeight") ?? 10, Int(c, "viewportHeight") ?? 4, () => { });
        sv.ScrollTo(0); frames.Add(new JsonObject { ["label"] = "top", ["top"] = sv.ScrollTop, ["following"] = sv.IsFollowingEnd });
        var returned = sv.ScrollBy(Int(c, "by") ?? 3);
        frames.Add(new JsonObject { ["label"] = "by", ["top"] = sv.ScrollTop, ["following"] = sv.IsFollowingEnd, ["returned"] = returned });
        sv.ScrollToEnd(); frames.Add(new JsonObject { ["label"] = "end", ["top"] = sv.ScrollTop, ["following"] = sv.IsFollowingEnd });
        sv.ScrollToStart(); frames.Add(new JsonObject { ["label"] = "start", ["top"] = sv.ScrollTop, ["following"] = sv.IsFollowingEnd });
        return new JsonObject { ["frames"] = frames, ["render"] = Lines(sv.Render(width)) };
    }

    private static JsonObject RunMarkdownCase(JsonObject c, int width)
    {
        var theme = new MarkdownTheme
        {
            Heading = s => $"[H:{s}]", Link = s => $"[L:{s}]", LinkUrl = s => $"[U:{s}]", Code = s => $"[C:{s}]",
            CodeBlock = s => $"[CB:{s}]", CodeBlockBorder = s => $"[CBB:{s}]", Quote = s => $"[Q:{s}]", QuoteBorder = s => $"[QB:{s}]",
            Hr = s => $"[HR:{s}]", ListBullet = s => $"[LB:{s}]", Bold = s => $"[B:{s}]", Italic = s => $"[I:{s}]",
            Strikethrough = s => $"[S:{s}]", Underline = s => $"[UL:{s}]",
        };
        var hasColor = c["color"]?.GetValue<bool>() == true;
        var md = new Markdown(PiJson.Str(c, "text") ?? "", Int(c, "paddingX") ?? 0, Int(c, "paddingY") ?? 0, theme,
            color: hasColor ? s => $"[FG:{s}]" : null);
        return new JsonObject { ["lines"] = Lines(md.Render(width)) };
    }
}
