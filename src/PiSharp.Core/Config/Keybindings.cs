using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using PiSharp.Core.Json;

namespace PiSharp.Core.Config;

public sealed class KeybindingDefinition
{
    public required string[] DefaultKeys { get; init; }
    public string? Description { get; init; }
}

public sealed class KeybindingConflict
{
    public required string Key { get; init; }
    public required List<string> Keybindings { get; init; }
}

public static class Keybindings
{
    private static readonly string[] TuiOrder =
    [
        "tui.editor.cursorUp", "tui.editor.cursorDown", "tui.editor.historyPrevious", "tui.editor.historyNext",
        "tui.editor.cursorLeft", "tui.editor.cursorRight", "tui.editor.cursorWordLeft", "tui.editor.cursorWordRight",
        "tui.editor.cursorLineStart", "tui.editor.cursorLineEnd", "tui.editor.jumpForward", "tui.editor.jumpBackward",
        "tui.editor.pageUp", "tui.editor.pageDown", "tui.editor.deleteCharBackward", "tui.editor.deleteCharForward",
        "tui.editor.deleteWordBackward", "tui.editor.deleteWordForward", "tui.editor.deleteToLineStart",
        "tui.editor.deleteToLineEnd", "tui.editor.yank", "tui.editor.yankPop", "tui.editor.undo",
        "tui.input.newLine", "tui.input.submit", "tui.input.tab", "tui.input.copy",
        "tui.select.up", "tui.select.down", "tui.select.pageUp", "tui.select.pageDown",
        "tui.select.confirm", "tui.select.cancel",
        "tui.altScreen.pageUp", "tui.altScreen.pageDown", "tui.altScreen.halfPageUp", "tui.altScreen.halfPageDown",
        "tui.altScreen.lineUp", "tui.altScreen.lineDown", "tui.altScreen.previousPrompt", "tui.altScreen.nextPrompt",
        "tui.altScreen.search", "tui.altScreen.searchNext", "tui.altScreen.searchPrevious", "tui.altScreen.searchClose",
        "tui.altScreen.top", "tui.altScreen.bottom",
    ];

    private static readonly string[] AppOrder =
    [
        "app.interrupt", "app.clear", "app.exit", "app.suspend", "app.thinking.cycle", "app.thinking.save",
        "app.model.cycleForward", "app.model.cycleBackward", "app.model.select", "app.tools.expand",
        "app.thinking.toggle", "app.session.toggleNamedFilter", "app.editor.external", "app.message.copy",
        "app.message.followUp", "app.message.dequeue", "app.clipboard.pasteImage", "app.session.new",
        "app.session.tree", "app.session.fork", "app.session.resume", "app.tree.foldOrUp", "app.tree.unfoldOrDown",
        "app.tree.editLabel", "app.tree.toggleLabelTimestamp", "app.session.togglePath", "app.session.toggleSort",
        "app.session.rename", "app.session.delete", "app.session.deleteNoninvasive", "app.models.save",
        "app.models.enableAll", "app.models.clearAll", "app.models.toggleProvider", "app.models.reorderUp",
        "app.models.reorderDown", "app.tree.filter.default", "app.tree.filter.noTools", "app.tree.filter.userOnly",
        "app.tree.filter.labeledOnly", "app.tree.filter.all", "app.tree.filter.cycleForward",
        "app.tree.filter.cycleBackward",
    ];

    public static readonly IReadOnlyDictionary<string, string> LegacyNameMigrations = new Dictionary<string, string>
    {
        ["cursorUp"] = "tui.editor.cursorUp",
        ["cursorDown"] = "tui.editor.cursorDown",
        ["cursorLeft"] = "tui.editor.cursorLeft",
        ["cursorRight"] = "tui.editor.cursorRight",
        ["cursorWordLeft"] = "tui.editor.cursorWordLeft",
        ["cursorWordRight"] = "tui.editor.cursorWordRight",
        ["cursorLineStart"] = "tui.editor.cursorLineStart",
        ["cursorLineEnd"] = "tui.editor.cursorLineEnd",
        ["jumpForward"] = "tui.editor.jumpForward",
        ["jumpBackward"] = "tui.editor.jumpBackward",
        ["pageUp"] = "tui.editor.pageUp",
        ["pageDown"] = "tui.editor.pageDown",
        ["deleteCharBackward"] = "tui.editor.deleteCharBackward",
        ["deleteCharForward"] = "tui.editor.deleteCharForward",
        ["deleteWordBackward"] = "tui.editor.deleteWordBackward",
        ["deleteWordForward"] = "tui.editor.deleteWordForward",
        ["deleteToLineStart"] = "tui.editor.deleteToLineStart",
        ["deleteToLineEnd"] = "tui.editor.deleteToLineEnd",
        ["yank"] = "tui.editor.yank",
        ["yankPop"] = "tui.editor.yankPop",
        ["undo"] = "tui.editor.undo",
        ["newLine"] = "tui.input.newLine",
        ["submit"] = "tui.input.submit",
        ["tab"] = "tui.input.tab",
        ["copy"] = "tui.input.copy",
        ["selectUp"] = "tui.select.up",
        ["selectDown"] = "tui.select.down",
        ["selectPageUp"] = "tui.select.pageUp",
        ["selectPageDown"] = "tui.select.pageDown",
        ["selectConfirm"] = "tui.select.confirm",
        ["selectCancel"] = "tui.select.cancel",
        ["interrupt"] = "app.interrupt",
        ["clear"] = "app.clear",
        ["exit"] = "app.exit",
        ["suspend"] = "app.suspend",
        ["cycleThinkingLevel"] = "app.thinking.cycle",
        ["cycleModelForward"] = "app.model.cycleForward",
        ["cycleModelBackward"] = "app.model.cycleBackward",
        ["selectModel"] = "app.model.select",
        ["expandTools"] = "app.tools.expand",
        ["toggleThinking"] = "app.thinking.toggle",
        ["toggleSessionNamedFilter"] = "app.session.toggleNamedFilter",
        ["externalEditor"] = "app.editor.external",
        ["followUp"] = "app.message.followUp",
        ["dequeue"] = "app.message.dequeue",
        ["pasteImage"] = "app.clipboard.pasteImage",
        ["newSession"] = "app.session.new",
        ["tree"] = "app.session.tree",
        ["fork"] = "app.session.fork",
        ["resume"] = "app.session.resume",
        ["treeFoldOrUp"] = "app.tree.foldOrUp",
        ["treeUnfoldOrDown"] = "app.tree.unfoldOrDown",
        ["treeEditLabel"] = "app.tree.editLabel",
        ["treeToggleLabelTimestamp"] = "app.tree.toggleLabelTimestamp",
        ["toggleSessionPath"] = "app.session.togglePath",
        ["toggleSessionSort"] = "app.session.toggleSort",
        ["renameSession"] = "app.session.rename",
        ["deleteSession"] = "app.session.delete",
        ["deleteSessionNoninvasive"] = "app.session.deleteNoninvasive",
    };

    public static readonly IReadOnlyList<string> KeyOrder = TuiOrder.Concat(AppOrder).ToList();

    private static string[] S(string s) => [s];
    private static string[] A(params string[] s) => s;

    public static bool IsWsl(string? platform = null, Func<string, string?>? getEnv = null, Func<string>? readProcVersion = null)
    {
        platform ??= OperatingSystem.IsWindows() ? "win32" : OperatingSystem.IsMacOS() ? "darwin" : OperatingSystem.IsLinux() ? "linux" : "unknown";
        if (platform != "linux") return false;
        getEnv ??= Environment.GetEnvironmentVariable;
        if (!string.IsNullOrEmpty(getEnv("WSL_DISTRO_NAME")) || !string.IsNullOrEmpty(getEnv("WSL_INTEROP")) || !string.IsNullOrEmpty(getEnv("WSLENV")))
            return true;
        try
        {
            var release = readProcVersion?.Invoke() ?? (File.Exists("/proc/version") ? File.ReadAllText("/proc/version") : null);
            return release is not null && Regex.IsMatch(release, "microsoft|wsl", RegexOptions.IgnoreCase);
        }
        catch { return false; }
    }

    public static bool UseWindowsKeybindings(string? platform = null, Func<string, string?>? getEnv = null) =>
        (platform ?? (OperatingSystem.IsWindows() ? "win32" : OperatingSystem.IsMacOS() ? "darwin" : "linux")) == "win32" || IsWsl(platform, getEnv);

    public static Dictionary<string, KeybindingDefinition> Definitions(string? platform = null)
    {
        var p = platform ?? (OperatingSystem.IsWindows() ? "win32" : OperatingSystem.IsMacOS() ? "darwin" : "linux");
        var win = UseWindowsKeybindings(platform);
        var dict = new Dictionary<string, KeybindingDefinition>
        {
            ["tui.editor.cursorUp"] = D("up", "Move cursor up"),
            ["tui.editor.cursorDown"] = D("down", "Move cursor down"),
            ["tui.editor.historyPrevious"] = D([], "Select previous prompt history entry"),
            ["tui.editor.historyNext"] = D([], "Select next prompt history entry"),
            ["tui.editor.cursorLeft"] = D(["left", "ctrl+b"], "Move cursor left"),
            ["tui.editor.cursorRight"] = D(["right", "ctrl+f"], "Move cursor right"),
            ["tui.editor.cursorWordLeft"] = D(["alt+left", "ctrl+left", "alt+b"], "Move cursor word left"),
            ["tui.editor.cursorWordRight"] = D(["alt+right", "ctrl+right", "alt+f"], "Move cursor word right"),
            ["tui.editor.cursorLineStart"] = D(["home", "ctrl+a"], "Move to line start"),
            ["tui.editor.cursorLineEnd"] = D(["end", "ctrl+e"], "Move to line end"),
            ["tui.editor.jumpForward"] = D("ctrl+]", "Jump forward to character"),
            ["tui.editor.jumpBackward"] = D("ctrl+alt+]", "Jump backward to character"),
            ["tui.editor.pageUp"] = D(["pageUp", "ctrl+pageUp"], "Page up"),
            ["tui.editor.pageDown"] = D(["pageDown", "ctrl+pageDown"], "Page down"),
            ["tui.editor.deleteCharBackward"] = D(["backspace", "shift+backspace"], "Delete character backward"),
            ["tui.editor.deleteCharForward"] = D(["delete", "shift+delete", "ctrl+d"], "Delete character forward"),
            ["tui.editor.deleteWordBackward"] = D(["ctrl+w", "alt+backspace"], "Delete word backward"),
            ["tui.editor.deleteWordForward"] = D(["alt+d", "alt+delete"], "Delete word forward"),
            ["tui.editor.deleteToLineStart"] = D("ctrl+u", "Delete to line start"),
            ["tui.editor.deleteToLineEnd"] = D("ctrl+k", "Delete to line end"),
            ["tui.editor.yank"] = D("ctrl+y", "Yank"),
            ["tui.editor.yankPop"] = D("alt+y", "Yank pop"),
            ["tui.editor.undo"] = D(p == "win32" ? "ctrl+z" : win ? "alt+z" : "ctrl+-", "Undo"),
            ["tui.input.newLine"] = D(["shift+enter", "ctrl+j"], "Insert newline"),
            ["tui.input.submit"] = D("enter", "Submit input"),
            ["tui.input.tab"] = D("tab", "Tab / autocomplete"),
            ["tui.input.copy"] = D("ctrl+c", "Copy selection"),
            ["tui.select.up"] = D("up", "Move selection up"),
            ["tui.select.down"] = D("down", "Move selection down"),
            ["tui.select.pageUp"] = D("pageUp", "Selection page up"),
            ["tui.select.pageDown"] = D("pageDown", "Selection page down"),
            ["tui.select.confirm"] = D("enter", "Confirm selection"),
            ["tui.select.cancel"] = D(["escape", "ctrl+c"], "Cancel selection"),
            ["tui.altScreen.pageUp"] = D("pageUp", "Scroll viewport up one page"),
            ["tui.altScreen.pageDown"] = D("pageDown", "Scroll viewport down page"),
            ["tui.altScreen.halfPageUp"] = D([], "Scroll viewport up half a page"),
            ["tui.altScreen.halfPageDown"] = D([], "Scroll viewport down half a page"),
            ["tui.altScreen.lineUp"] = D([], "Scroll viewport up one line"),
            ["tui.altScreen.lineDown"] = D([], "Scroll viewport down one line"),
            ["tui.altScreen.previousPrompt"] = D(win ? S("ctrl+up") : A("ctrl+shift+up", "ctrl+up"), "Jump to previous semantic prompt"),
            ["tui.altScreen.nextPrompt"] = D(win ? S("ctrl+down") : A("ctrl+shift+down", "ctrl+down"), "Jump to next semantic prompt"),
            ["tui.altScreen.search"] = D(win ? "ctrl+f" : "ctrl+shift+f", "Search the primary scroll view"),
            ["tui.altScreen.searchNext"] = D(["enter", "ctrl+g"], "Select the next search match"),
            ["tui.altScreen.searchPrevious"] = D(["shift+enter", "ctrl+shift+g"], "Select the previous search match"),
            ["tui.altScreen.searchClose"] = D("escape", "Close transcript search"),
            ["tui.altScreen.top"] = D("ctrl+home", "Scroll viewport to top"),
            ["tui.altScreen.bottom"] = D("ctrl+end", "Scroll viewport to bottom"),
            ["app.interrupt"] = D("escape", "Cancel or abort"),
            ["app.clear"] = D("ctrl+c", "Clear editor"),
            ["app.exit"] = D("ctrl+d", "Exit when editor is empty"),
            ["app.suspend"] = D(p == "win32" ? A() : S("ctrl+z"), "Suspend to background"),
            ["app.thinking.cycle"] = D("shift+tab", "Cycle thinking level"),
            ["app.thinking.save"] = D("ctrl+s", "Save thinking level"),
            ["app.model.cycleForward"] = D("ctrl+p", "Cycle to next model"),
            ["app.model.cycleBackward"] = D(win ? "alt+p" : "shift+ctrl+p", "Cycle to previous model"),
            ["app.model.select"] = D("ctrl+l", "Open model selector"),
            ["app.tools.expand"] = D("ctrl+o", "Toggle tool output"),
            ["app.thinking.toggle"] = D("ctrl+t", "Toggle thinking blocks"),
            ["app.session.toggleNamedFilter"] = D("ctrl+n", "Toggle named session filter"),
            ["app.editor.external"] = D("ctrl+g", "Open external editor"),
            ["app.message.copy"] = D("ctrl+x", "Copy selection or last assistant message"),
            ["app.message.followUp"] = D(win ? "ctrl+q" : "alt+enter", "Queue follow-up message"),
            ["app.message.dequeue"] = D(win ? "alt+q" : "alt+up", "Restore queued messages"),
            ["app.clipboard.pasteImage"] = D(win ? A("alt+v", "ctrl+v") : S("ctrl+v"), "Paste files on macOS, images, or text from clipboard"),
            ["app.session.new"] = D([], "Start a new session"),
            ["app.session.tree"] = D([], "Open session tree"),
            ["app.session.fork"] = D([], "Fork current session"),
            ["app.session.resume"] = D([], "Resume a session"),
            ["app.tree.foldOrUp"] = D(p == "darwin" ? A("alt+left", "ctrl+left") : A("ctrl+left", "alt+left"), "Fold tree branch or move up"),
            ["app.tree.unfoldOrDown"] = D(p == "darwin" ? A("alt+right", "ctrl+right") : A("ctrl+right", "alt+right"), "Unfold tree branch or move down"),
            ["app.tree.editLabel"] = D("shift+l", "Edit tree label"),
            ["app.tree.toggleLabelTimestamp"] = D("shift+t", "Toggle tree label timestamps"),
            ["app.session.togglePath"] = D("ctrl+p", "Toggle session path display"),
            ["app.session.toggleSort"] = D("ctrl+s", "Toggle session sort mode"),
            ["app.session.rename"] = D("ctrl+r", "Rename session"),
            ["app.session.delete"] = D("ctrl+d", "Delete session"),
            ["app.session.deleteNoninvasive"] = D("ctrl+backspace", "Delete session when query is empty"),
            ["app.models.save"] = D("ctrl+s", "Save model selection"),
            ["app.models.enableAll"] = D("ctrl+a", "Enable all models"),
            ["app.models.clearAll"] = D("ctrl+x", "Clear all models"),
            ["app.models.toggleProvider"] = D("ctrl+p", "Toggle all models for provider"),
            ["app.models.reorderUp"] = D("alt+up", "Move model up in order"),
            ["app.models.reorderDown"] = D("alt+down", "Move model down in order"),
            ["app.tree.filter.default"] = D("ctrl+d", "Tree filter: default view"),
            ["app.tree.filter.noTools"] = D("ctrl+t", "Tree filter: hide tool results"),
            ["app.tree.filter.userOnly"] = D("ctrl+u", "Tree filter: user messages only"),
            ["app.tree.filter.labeledOnly"] = D("ctrl+l", "Tree filter: labeled entries only"),
            ["app.tree.filter.all"] = D("ctrl+a", "Tree filter: show all entries"),
            ["app.tree.filter.cycleForward"] = D("ctrl+o", "Tree filter: cycle forward"),
            ["app.tree.filter.cycleBackward"] = D("shift+ctrl+o", "Tree filter: cycle backward"),
        };
        // Reorder dictionary in KEYBINDINGS insertion order.
        var ordered = new Dictionary<string, KeybindingDefinition>();
        foreach (var key in KeyOrder) if (dict.TryGetValue(key, out var d)) ordered[key] = d;
        return ordered;
    }

    private static KeybindingDefinition D(string s, string description) => new() { DefaultKeys = [s], Description = description };
    private static KeybindingDefinition D(string[] s, string description) => new() { DefaultKeys = s, Description = description };

    private static readonly string[] SpecialKeys =
    [
        "escape", "esc", "enter", "return", "tab", "space", "backspace", "delete", "insert", "clear", "home", "end",
        "pageUp", "pageDown", "up", "down", "left", "right", "f1", "f2", "f3", "f4", "f5", "f6", "f7", "f8", "f9",
        "f10", "f11", "f12", "`", "-", "=", "[", "]", "\\", ";", "'", ",", ".", "/", "!", "@", "#", "$", "%", "^",
        "&", "*", "(", ")", "_", "+", "|", "~", "{", "}", ":", "<", ">", "?",
    ];

    private static readonly string[] Modifiers = ["ctrl", "shift", "alt", "super"];
    private static readonly Regex KeyIdRe = BuildKeyIdRegex();

    private static Regex BuildKeyIdRegex()
    {
        var baseParts = SpecialKeys.Select(Regex.Escape).ToList();
        baseParts.Insert(0, "[a-z0-9]");
        var basePattern = "(?:" + string.Join("|", baseParts) + ")";
        var dup = string.Join("|", Modifiers.Select(m => Regex.Escape(m) + @"\+.*" + Regex.Escape(m) + @"\+"));
        return new Regex(@"^(?!.*(?:" + dup + @"))(?:(?:" + string.Join("|", Modifiers) + @")\+){0,4}" + basePattern + "$", RegexOptions.Compiled);
    }

    public static bool IsValidKeyId(string value) => KeyIdRe.IsMatch(value);

    public static bool IsValidValue(JsonNode? value)
    {
        if (value is JsonValue v && v.TryGetValue<string>(out var s)) return IsValidKeyId(s);
        if (value is JsonArray arr) return arr.All(item => item is JsonValue iv && iv.TryGetValue<string>(out var s) && IsValidKeyId(s));
        return false;
    }

    public static (Dictionary<string, JsonNode?> Config, bool Migrated) MigrateConfig(JsonObject raw)
    {
        var config = new Dictionary<string, JsonNode?>();
        var migrated = false;
        foreach (var (key, value) in raw)
        {
            var nextKey = LegacyNameMigrations.TryGetValue(key, out var mapped) ? mapped : key;
            if (nextKey != key) migrated = true;
            if (key != nextKey && raw.ContainsKey(nextKey)) { migrated = true; continue; }
            config[nextKey] = value?.DeepClone();
        }
        return (OrderConfig(config), migrated);
    }

    public static Dictionary<string, JsonNode?> OrderConfig(Dictionary<string, JsonNode?> config)
    {
        var ordered = new Dictionary<string, JsonNode?>();
        foreach (var key in KeyOrder)
            if (config.TryGetValue(key, out var value)) ordered[key] = value;
        foreach (var key in config.Keys.Where(k => !ordered.ContainsKey(k)).OrderBy(k => k, StringComparer.Ordinal))
            ordered[key] = config[key];
        return ordered;
    }

    public static JsonObject ConfigToJson(Dictionary<string, JsonNode?> config)
    {
        var o = new JsonObject();
        foreach (var (k, v) in config) o[k] = v?.DeepClone();
        return o;
    }
}

public sealed class KeybindingsManager
{
    private readonly Dictionary<string, KeybindingDefinition> _definitions;
    private Dictionary<string, JsonNode?> _userBindings;
    private readonly string? _configPath;
    private string? _loadError;

    public KeybindingsManager(Dictionary<string, KeybindingDefinition>? definitions = null, Dictionary<string, JsonNode?>? userBindings = null, string? configPath = null, string? loadError = null)
    {
        _definitions = definitions ?? Keybindings.Definitions();
        _userBindings = userBindings ?? new();
        _configPath = configPath;
        _loadError = loadError;
    }

    public static KeybindingsManager Create(string agentDir)
    {
        var path = Path.Combine(agentDir, "keybindings.json");
        var (bindings, error) = LoadFromFile(path);
        return new KeybindingsManager(Keybindings.Definitions(), bindings, path, error);
    }

    private static (Dictionary<string, JsonNode?> Bindings, string? Error) LoadFromFile(string path)
    {
        if (!File.Exists(path)) return (new(), null);
        try
        {
            var rawText = File.ReadAllText(path);
            var text = ModelConfig.StripBom(rawText);
            JsonNode? node;
            try { node = PiJson.Parse(text); }
            catch (Exception ex) { return (new(), $"Invalid keybindings file {path}: {PiJson.DescribeJsonParseError(text, ex)}"); }
            if (node is not JsonObject obj) return (new(), $"Invalid keybindings file {path}: expected a JSON object");
            var (migrated, _) = Keybindings.MigrateConfig(obj);
            var filtered = new Dictionary<string, JsonNode?>();
            foreach (var (k, v) in migrated)
            {
                if (k == "$schema") continue;
                if (Keybindings.IsValidValue(v)) filtered[k] = v?.DeepClone();
            }
            return (filtered, null);
        }
        catch (Exception ex)
        {
            return (new(), $"Invalid keybindings file {path}: {ex.Message}");
        }
    }

    public string? GetLoadError() => _loadError;
    public Dictionary<string, JsonNode?> GetUserBindings() => _userBindings.ToDictionary(kv => kv.Key, kv => kv.Value?.DeepClone());
    public void Reload()
    {
        if (_configPath is null) return;
        var (bindings, error) = LoadFromFile(_configPath);
        _userBindings = bindings;
        _loadError = error;
    }

    private static string[] NormalizeKeys(JsonNode? value)
    {
        if (value is null) return [];
        if (value is JsonValue v && v.TryGetValue<string>(out var s)) return [s];
        if (value is JsonArray arr) return arr.OfType<JsonValue>().Select(x => x.TryGetValue<string>(out var s) ? s : null).Where(x => x is not null).Cast<string>().Distinct().ToArray();
        return [];
    }

    public string[] GetKeys(string keybinding)
    {
        if (_definitions.TryGetValue(keybinding, out var def))
        {
            if (_userBindings.TryGetValue(keybinding, out var user)) return NormalizeKeys(user);
            return def.DefaultKeys;
        }
        return _userBindings.TryGetValue(keybinding, out var u) ? NormalizeKeys(u) : [];
    }

    public KeybindingDefinition? GetDefinition(string keybinding) => _definitions.GetValueOrDefault(keybinding);

    public List<KeybindingConflict> GetConflicts()
    {
        var claims = new Dictionary<string, List<string>>();
        foreach (var (id, value) in _userBindings)
            if (_definitions.ContainsKey(id))
                foreach (var key in NormalizeKeys(value))
                {
                    if (!claims.TryGetValue(key, out var list)) claims[key] = list = new();
                    if (!list.Contains(id)) list.Add(id);
                }
        return claims.Where(kv => kv.Value.Count > 1).Select(kv => new KeybindingConflict { Key = kv.Key, Keybindings = kv.Value }).ToList();
    }

    public Dictionary<string, JsonNode?> GetResolvedBindings()
    {
        var resolved = new Dictionary<string, JsonNode?>();
        foreach (var id in _definitions.Keys)
        {
            var keys = GetKeys(id);
            resolved[id] = keys.Length == 1 ? JsonValue.Create(keys[0]) : new JsonArray(keys.Select(k => (JsonNode?)JsonValue.Create(k)).ToArray());
        }
        return resolved;
    }

    public void SetUserBindings(Dictionary<string, JsonNode?> bindings) => _userBindings = bindings;
}
