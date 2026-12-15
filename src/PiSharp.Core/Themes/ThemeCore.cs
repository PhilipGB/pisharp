using System.Globalization;
using System.Reflection;
using System.Text.Json.Nodes;
using PiSharp.Core.Json;
using PiSharp.Core.Paths;
using PiSharp.Core.Terminal;

namespace PiSharp.Core.Themes;

public sealed class ThemeStyle
{
    public object? Fg { get; init; }
    public object? Bg { get; init; }
    public bool Bold { get; init; }
    public bool Dim { get; init; }
    public bool Italic { get; init; }
    public bool Underline { get; init; }
    public bool Inverse { get; init; }
    public bool Strikethrough { get; init; }
}

public sealed class Theme
{
    private readonly Dictionary<string, string> _fgAnsi = new();
    private readonly Dictionary<string, string> _bgAnsi = new();
    private readonly Dictionary<string, Color> _concreteColors = new();
    private readonly List<string> _defaultForegroundTokens = new();
    private readonly List<string> _defaultBackgroundTokens = new();
    private readonly HashSet<string> _dimTokens;
    private readonly string? _ownAppearance;
    private readonly string _mode;
    private TerminalColors? _resolvedFor;
    private Dictionary<string, Color>? _resolvedColors;

    public string? Name { get; }
    public string? SourcePath { get; }

    internal Theme(
        IReadOnlyList<(string Token, JsonColorValue Value)> fgColors,
        IReadOnlyList<(string Token, JsonColorValue Value)> bgColors,
        string mode,
        string? name = null,
        string? sourcePath = null,
        string? appearance = null,
        IEnumerable<string>? dim = null)
    {
        Name = name;
        SourcePath = sourcePath;
        _mode = mode;
        _dimTokens = new HashSet<string>(dim ?? [], StringComparer.Ordinal);
        var merged = new List<(string Token, JsonColorValue Value)>();
        merged.AddRange(fgColors);
        merged.AddRange(bgColors);
        var withFallbacks = ThemeLibrary.WithThemeTokenFallbacks(merged);
        var fgList = withFallbacks.Where(t => ThemeTokens.SlotOf(t.Token) == "foreground").ToList();
        var bgList = withFallbacks.Where(t => ThemeTokens.SlotOf(t.Token) == "background").ToList();
        var concreteForegrounds = new List<Color>();
        var concreteBackgrounds = new List<Color>();
        string AddToken(string token, JsonColorValue value, bool isBackground)
        {
            if (!value.IsNumber && value.StringValue == "")
            {
                (isBackground ? _defaultBackgroundTokens : _defaultForegroundTokens).Add(token);
                return isBackground ? "\x1b[49m" : "\x1b[39m";
            }
            var color = value.IsNumber ? ThemeColors.ParseColor(value.NumberValue!.Value) : ThemeColors.ParseColor(value.StringValue!);
            _concreteColors[token] = color;
            (isBackground ? concreteBackgrounds : concreteForegrounds).Add(color);
            return isBackground ? ThemeColors.BackgroundAnsi(color, mode) : ThemeColors.ForegroundAnsi(color, mode);
        }
        foreach (var (token, value) in fgList) _fgAnsi[token] = AddToken(token, value, false);
        foreach (var (token, value) in bgList) _bgAnsi[token] = AddToken(token, value, true);
        _ownAppearance = appearance ?? DetectAppearance(concreteForegrounds, concreteBackgrounds);
    }

    private static double? AverageLightness(List<Color> colors)
    {
        var fixedColors = colors.Where(c => c.Kind != ColorKind.Indexed || c.Index >= 16).ToList();
        if (fixedColors.Count == 0) return null;
        return fixedColors.Average(c => ThemeColors.ColorToOklch(c).L);
    }

    private static string? DetectAppearance(List<Color> foregrounds, List<Color> backgrounds)
    {
        var fg = AverageLightness(foregrounds);
        var bg = AverageLightness(backgrounds);
        if (fg is not null && bg is not null) return bg < fg ? "dark" : "light";
        if (bg is not null) return bg < 0.5 ? "dark" : "light";
        if (fg is not null) return fg > 0.5 ? "dark" : "light";
        return null;
    }

    public string Appearance => _ownAppearance ?? ThemeLibrary.GetTerminalTheme();

    public Dictionary<string, Color> Colors
    {
        get
        {
            var terminal = ThemeLibrary.TerminalColorsState;
            if (!ReferenceEquals(_resolvedFor, terminal) || _resolvedColors is null)
            {
                var appearance = Appearance;
                var guess = appearance == "dark"
                    ? (Foreground: ThemeColors.ParseColor("#e5e5e7"), Background: ThemeColors.ParseColor("#000000"))
                    : (Foreground: ThemeColors.ParseColor("#000000"), Background: ThemeColors.ParseColor("#ffffff"));
                Color ToColor(RgbColor? rgb, Color fallback) => rgb is { } c ? Color.FromRgb(c.R, c.G, c.B) : fallback;
                var foreground = ToColor(terminal.Foreground, guess.Foreground);
                var background = ToColor(terminal.Background, guess.Background);
                var colors = new Dictionary<string, Color>(_concreteColors);
                foreach (var token in _defaultForegroundTokens) colors[token] = foreground;
                foreach (var token in _defaultBackgroundTokens) colors[token] = background;
                foreach (var token in _dimTokens)
                    if (colors.TryGetValue(token, out var color)) colors[token] = ThemeColors.MixColors(color, background, 0.4);
                _resolvedFor = terminal;
                _resolvedColors = colors;
            }
            return _resolvedColors;
        }
    }

    public string Style(string text, ThemeStyle style)
    {
        var dim = style.Dim || (style.Fg is string fgToken && _dimTokens.Contains(fgToken));
        string? fgAnsi = style.Fg switch
        {
            null => null,
            string token => TokenAnsi(_fgAnsi, token),
            Color color => ThemeColors.ForegroundAnsi(color, _mode),
            _ => throw new InvalidOperationException("Invalid foreground style"),
        };
        string? bgAnsi = style.Bg switch
        {
            null => null,
            string token => TokenAnsi(_bgAnsi, token),
            Color color => ThemeColors.BackgroundAnsi(color, _mode),
            _ => throw new InvalidOperationException("Invalid background style"),
        };
        return ThemeColors.StyleTextWithAnsi(text, fgAnsi, bgAnsi, new TextAttributes
        {
            Bold = style.Bold, Dim = dim, Italic = style.Italic, Underline = style.Underline,
            Inverse = style.Inverse, Strikethrough = style.Strikethrough,
        });
    }

    public string Fg(string color, string text)
    {
        var ansi = TokenAnsi(_fgAnsi, color);
        if (_dimTokens.Contains(color)) return $"{ansi}\x1b[2m{text}\x1b[22;39m";
        return $"{ansi}{text}\x1b[39m";
    }

    public string Bg(string color, string text) => $"{TokenAnsi(_bgAnsi, color)}{text}\x1b[49m";

    private static string TokenAnsi(Dictionary<string, string> map, string token) =>
        map.TryGetValue(token, out var value) ? value : throw new InvalidOperationException($"Unknown theme color: {token}");

    public string Bold(string text) => $"\x1b[1m{text}\x1b[22m";
    public string Italic(string text) => $"\x1b[3m{text}\x1b[23m";
    public string Underline(string text) => $"\x1b[4m{text}\x1b[24m";
    public string Inverse(string text) => $"\x1b[7m{text}\x1b[27m";
    public string Strikethrough(string text) => $"\x1b[9m{text}\x1b[29m";

    public string GetFgAnsi(string color)
    {
        var ansi = TokenAnsi(_fgAnsi, color);
        return _dimTokens.Contains(color) ? $"{ansi}\x1b[2m" : ansi;
    }

    public string GetBgAnsi(string color) => TokenAnsi(_bgAnsi, color);
    public string GetColorMode() => _mode;

    public Func<string, string> GetThinkingBorderColor(string level) => level switch
    {
        "off" => s => Fg("thinkingOff", s),
        "minimal" => s => Fg("thinkingMinimal", s),
        "low" => s => Fg("thinkingLow", s),
        "medium" => s => Fg("thinkingMedium", s),
        "high" => s => Fg("thinkingHigh", s),
        "xhigh" => s => Fg("thinkingXhigh", s),
        "max" => s => Fg("thinkingMax", s),
        _ => s => Fg("thinkingOff", s),
    };

    public Func<string, string> GetBashModeBorderColor() => s => Fg("bashMode", s);
}

public sealed record ThemeInfo(string Name, string? Path);
public sealed record AutoThemeSetting(string LightTheme, string DarkTheme);
public sealed record ThemeExportColors(string? PageBg, string? CardBg, string? InfoBg);
public readonly record struct JsonColorValue(string? StringValue, double? NumberValue)
{
    public static JsonColorValue FromString(string s) => new(s, null);
    public static JsonColorValue FromNumber(double n) => new(null, n);
    public static JsonColorValue Empty => new("", null);
    public bool IsNumber => NumberValue is not null;
}

public static class ThemeLibrary
{
    public const string SystemThemeName = "system";
    private static Action<string, JsonNode?>? _validator;
    private static readonly List<KeyValuePair<string, Theme>> RegisteredThemes = new();
    private static Dictionary<string, JsonObject>? _builtinJson;
    private static TerminalColors _terminalColorsState = new();
    private static string? _terminalColorScheme;
    private static bool _terminalColorsPending;
    private static Theme? _globalTheme;
    private static string? _currentThemeName;
    private static Action? _onThemeChange;
    private static FileSystemWatcher? _themeWatcher;
    private static System.Threading.Timer? _themeReloadTimer;
    private static DateTime _themeReloadDue;

    internal static TerminalColors TerminalColorsState => _terminalColorsState;
    public static string? CurrentThemeName => _currentThemeName;
    public static Theme? GlobalTheme => _globalTheme;

    public static void SetThemeJsonValidator(Action<string, JsonNode?>? validator) => _validator = validator;

    public static void SetTerminalColors(TerminalColors colors)
    {
        _terminalColorsState = new TerminalColors
        {
            Foreground = colors.Foreground,
            Background = colors.Background,
            Palette = colors.Palette?.ToArray(),
        };
        _terminalColorsPending = false;
    }

    public static void SetTerminalColorScheme(string? scheme) => _terminalColorScheme = scheme;
    public static void MarkTerminalColorsPending() => _terminalColorsPending = true;

    public static void SetRegisteredThemes(IEnumerable<Theme> themes)
    {
        RegisteredThemes.Clear();
        foreach (var theme in themes)
        {
            if (string.IsNullOrEmpty(theme.Name)) continue;
            if (theme.Name!.Contains('/'))
                throw new InvalidOperationException(
                    $"Invalid theme name \"{theme.Name}\": theme names cannot contain \"/\" because it is reserved for automatic light/dark theme settings.");
            var index = RegisteredThemes.FindIndex(t => t.Key == theme.Name);
            if (index >= 0) RegisteredThemes[index] = new(theme.Name, theme);
            else RegisteredThemes.Add(new(theme.Name, theme));
        }
    }

    internal static List<(string Token, JsonColorValue Value)> WithThemeTokenFallbacks(IReadOnlyList<(string Token, JsonColorValue Value)> values)
    {
        var map = new Dictionary<string, JsonColorValue>(StringComparer.Ordinal);
        var order = new List<string>();
        foreach (var (token, value) in values)
        {
            if (!map.ContainsKey(token)) order.Add(token);
            map[token] = value;
        }
        foreach (var descriptor in ThemeTokens.All)
        {
            if (descriptor.Fallback is null) continue;
            if (map.ContainsKey(descriptor.Name)) continue;
            if (!map.TryGetValue(descriptor.Fallback, out var fallbackValue))
                throw new InvalidOperationException($"Theme token {descriptor.Name} has unresolved fallback {descriptor.Fallback}");
            map[descriptor.Name] = fallbackValue;
            order.Add(descriptor.Name);
        }
        return order.Select(t => (t, map[t])).ToList();
    }

    public static string GetThemesDir()
    {
        var packageDir = PiPaths.GetPackageDir();
        var srcOrDist = Directory.Exists(Path.Combine(packageDir, "src")) ? "src" : "dist";
        return Path.Combine(packageDir, srcOrDist, "modes", "interactive", "theme");
    }

    public static string GetCustomThemesDir() => Path.Combine(PiPaths.GetAgentDir(), "themes");

    private static JsonObject LoadEmbeddedTheme(string name)
    {
        var asm = Assembly.GetExecutingAssembly();
        using var stream = asm.GetManifestResourceStream($"PiSharp.Core.Resources.Themes.{name}.json")
            ?? throw new InvalidOperationException($"Missing built-in theme {name}");
        using var reader = new StreamReader(stream);
        return (JsonObject)PiJson.Parse(reader.ReadToEnd())!;
    }

    private static Dictionary<string, JsonObject> BuiltinJson()
    {
        if (_builtinJson is not null) return _builtinJson;
        _builtinJson = new Dictionary<string, JsonObject>(StringComparer.Ordinal)
        {
            ["dark"] = LoadEmbeddedTheme("dark"),
            ["light"] = LoadEmbeddedTheme("light"),
        };
        return _builtinJson;
    }

    private static Dictionary<string, Theme> BuiltinThemes()
    {
        var result = new Dictionary<string, Theme>(StringComparer.Ordinal);
        foreach (var (name, json) in BuiltinJson()) result[name] = CreateTheme(json, null, null);
        return result;
    }

    private static string StripBom(string text) => text.Length > 0 && text[0] == '\uFEFF' ? text[1..] : text;

    private static JsonObject ParseThemeJson(string label, JsonNode? json)
    {
        if (_validator is not null)
        {
            _validator(label, json);
            return json is JsonObject o ? o : new JsonObject();
        }
        if (json is not JsonObject obj || !obj.ContainsKey("colors"))
            throw new InvalidOperationException($"Invalid theme \"{label}\": expected an object with a \"colors\" map.");
        return obj;
    }

    private static string DescribeThemeJsonParseError(string text, Exception ex)
    {
        var message = PiJson.DescribeJsonParseError(text, ex);
        if (string.IsNullOrWhiteSpace(text)) message = "Unexpected end of JSON input";
        return $"SyntaxError: {message}";
    }

    private static JsonObject ParseThemeJsonContent(string label, string content)
    {
        var stripped = StripBom(content);
        JsonNode? json;
        try
        {
            json = PiJson.Parse(stripped);
        }
        catch (Exception ex)
        {
            var message = DescribeThemeJsonParseError(stripped, ex);
            throw new InvalidOperationException($"Failed to parse theme {label}: {message}");
        }
        return ParseThemeJson(label, json);
    }

    private static JsonObject LoadThemeJson(string name)
    {
        var builtin = BuiltinJson();
        if (builtin.TryGetValue(name, out var builtinJson))
            return builtinJson;
        var registered = RegisteredThemes.FirstOrDefault(t => t.Key == name).Value;
        if (registered is not null)
        {
            if (!string.IsNullOrEmpty(registered.SourcePath))
            {
                var content = File.ReadAllText(registered.SourcePath!);
                return ParseThemeJsonContent(registered.SourcePath!, content);
            }
            throw new InvalidOperationException($"Theme \"{name}\" does not have a source path for export");
        }
        var themePath = Path.Combine(GetCustomThemesDir(), $"{name}.json");
        if (!File.Exists(themePath)) throw new InvalidOperationException($"Theme not found: {name}");
        return ParseThemeJsonContent(name, File.ReadAllText(themePath));
    }

    private static JsonColorValue NodeToColorValue(JsonNode? node)
    {
        if (node is JsonValue v)
        {
            if (v.TryGetValue<string>(out var s)) return JsonColorValue.FromString(s);
            if (v.TryGetValue<double>(out var d)) return JsonColorValue.FromNumber(d);
            if (v.TryGetValue<long>(out var l)) return JsonColorValue.FromNumber(l);
            if (v.TryGetValue<int>(out var i)) return JsonColorValue.FromNumber(i);
        }
        return JsonColorValue.FromString("");
    }

    private static JsonColorValue ResolveVarRefs(JsonColorValue value, Dictionary<string, JsonColorValue> vars, HashSet<string>? visited = null)
    {
        if (value.IsNumber) return value;
        var str = value.StringValue ?? "";
        if (str.Length == 0 || str.StartsWith('#') ||
            System.Text.RegularExpressions.Regex.IsMatch(str, @"^ok(lch|hsl)\(", System.Text.RegularExpressions.RegexOptions.IgnoreCase))
            return value;
        visited ??= new HashSet<string>(StringComparer.Ordinal);
        if (visited.Contains(str)) throw new InvalidOperationException($"Circular variable reference detected: {str}");
        if (!vars.TryGetValue(str, out var varValue)) throw new InvalidOperationException($"Variable reference not found: {str}");
        visited.Add(str);
        return ResolveVarRefs(varValue, vars, visited);
    }

    private static Dictionary<string, JsonColorValue> ReadVars(JsonObject? vars)
    {
        var result = new Dictionary<string, JsonColorValue>(StringComparer.Ordinal);
        if (vars is not null)
            foreach (var (k, v) in vars)
                result[k] = NodeToColorValue(v);
        return result;
    }

    private static List<(string Token, JsonColorValue Value)> ResolveThemeColors(JsonObject colors, JsonObject? vars)
    {
        var varMap = ReadVars(vars);
        var result = new List<(string, JsonColorValue)>();
        foreach (var (token, node) in colors)
        {
            var value = NodeToColorValue(node);
            result.Add((token, ResolveVarRefs(value, varMap)));
        }
        return result;
    }

    public static Theme CreateTheme(JsonObject themeJson, string? mode = null, string? sourcePath = null)
    {
        var colorMode = mode ?? TerminalImage.GetTerminalColorMode();
        var colorsObj = themeJson["colors"] as JsonObject ?? new JsonObject();
        var vars = themeJson["vars"] as JsonObject;
        var resolved = WithThemeTokenFallbacks(ResolveThemeColors(colorsObj, vars));
        var fg = resolved.Where(t => ThemeTokens.SlotOf(t.Token) == "foreground").ToList();
        var bg = resolved.Where(t => ThemeTokens.SlotOf(t.Token) == "background").ToList();
        var name = themeJson["name"] is JsonValue nv && nv.TryGetValue<string>(out var ns) ? ns : null;
        var appearance = themeJson["appearance"] is JsonValue av && av.TryGetValue<string>(out var aps) ? aps : null;
        return new Theme(fg, bg, colorMode, name, sourcePath, appearance);
    }

    private static Theme CreateSystemTheme(string? mode = null)
    {
        var terminal = _terminalColorsState;
        var generated = ThemeSystem.GenerateSystemThemeColors(new SystemThemeInput
        {
            Foreground = terminal.Foreground,
            Background = terminal.Background,
            Palette = terminal.Palette,
            Saturation = _terminalColorsPending ? 0 : 1,
            AppearanceHint = GetTerminalTheme(),
        });
        var list = generated.Colors.Select(kv => (kv.Key, kv.Value)).ToList();
        var withFallbacks = WithThemeTokenFallbacks(list);
        var fg = withFallbacks.Where(t => ThemeTokens.SlotOf(t.Token) == "foreground").ToList();
        var bg = withFallbacks.Where(t => ThemeTokens.SlotOf(t.Token) == "background").ToList();
        return new Theme(fg, bg, mode ?? TerminalImage.GetTerminalColorMode(), SystemThemeName, null, generated.Appearance, generated.Dim);
    }

    public static Theme LoadThemeFromPath(string themePath, string? mode = null)
    {
        var content = File.ReadAllText(themePath);
        var themeJson = ParseThemeJsonContent(themePath, content);
        return CreateTheme(themeJson, mode, themePath);
    }

    private static Theme LoadTheme(string name, string? mode = null)
    {
        if (name == SystemThemeName) return CreateSystemTheme(mode);
        var registered = RegisteredThemes.FirstOrDefault(t => t.Key == name).Value;
        if (registered is not null) return registered;
        var themeJson = LoadThemeJson(name);
        return CreateTheme(themeJson, mode);
    }

    public static Theme? GetThemeByName(string name)
    {
        try { return LoadTheme(name); }
        catch { return null; }
    }

    private static List<ThemeInfo> GetCustomThemeInfos()
    {
        var dir = GetCustomThemesDir();
        var result = new List<ThemeInfo>();
        if (!Directory.Exists(dir)) return result;
        try
        {
            foreach (var file in Directory.GetFiles(dir))
            {
                if (!file.EndsWith(".json", StringComparison.Ordinal)) continue;
                try
                {
                    var theme = LoadThemeFromPath(file);
                    if (!string.IsNullOrEmpty(theme.Name)) result.Add(new ThemeInfo(theme.Name!, file));
                }
                catch { }
            }
        }
        catch { }
        return result;
    }

    public static List<ThemeInfo> GetAvailableThemesWithPaths()
    {
        var result = new List<ThemeInfo>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        void Add(ThemeInfo info)
        {
            if (!seen.Add(info.Name)) return;
            result.Add(info);
        }
        Add(new ThemeInfo(SystemThemeName, null));
        var themesDir = GetThemesDir();
        foreach (var name in BuiltinJson().Keys)
            Add(new ThemeInfo(name, Path.Combine(themesDir, $"{name}.json")));
        foreach (var info in GetCustomThemeInfos()) Add(info);
        foreach (var (name, theme) in RegisteredThemes) Add(new ThemeInfo(name, theme.SourcePath));

        var compare = CultureInfo.GetCultureInfo("en-US").CompareInfo;
        result.Sort((a, b) =>
        {
            if (a.Name == SystemThemeName) return b.Name == SystemThemeName ? 0 : -1;
            if (b.Name == SystemThemeName) return 1;
            return compare.Compare(a.Name, b.Name);
        });
        return result;
    }

    public static List<string> GetAvailableThemes() => GetAvailableThemesWithPaths().Select(t => t.Name).ToList();

    public static AutoThemeSetting? ParseAutoThemeSetting(string? themeSetting)
    {
        if (string.IsNullOrEmpty(themeSetting)) return null;
        var slashIndex = themeSetting.IndexOf('/');
        if (slashIndex == -1 || themeSetting.IndexOf('/', slashIndex + 1) != -1) return null;
        var lightTheme = themeSetting[..slashIndex].Trim();
        var darkTheme = themeSetting[(slashIndex + 1)..].Trim();
        if (lightTheme.Length == 0 || darkTheme.Length == 0) return null;
        return new AutoThemeSetting(lightTheme, darkTheme);
    }

    public static string? ResolveThemeSetting(string? themeSetting, string terminalTheme)
    {
        var auto = ParseAutoThemeSetting(themeSetting);
        if (auto is not null) return terminalTheme == "light" ? auto.LightTheme : auto.DarkTheme;
        if (themeSetting is null) return null;
        if (themeSetting.Contains('/')) return null;
        return themeSetting;
    }

    public static string? DetectColorFgBgTheme(IReadOnlyDictionary<string, string?>? env = null)
    {
        string? value = env is not null
            ? (env.TryGetValue("COLORFGBG", out var v) ? v : null)
            : Environment.GetEnvironmentVariable("COLORFGBG");
        if (string.IsNullOrEmpty(value)) return null;
        var parts = value.Split(';');
        var bg = parts[^1].Trim();
        if (!System.Text.RegularExpressions.Regex.IsMatch(bg, @"\A[0-9]{1,2}\z")) return null;
        var index = int.Parse(bg, CultureInfo.InvariantCulture);
        if (index > 15) return null;
        return index <= 6 || index == 8 ? "dark" : "light";
    }

    public static string DetectTerminalTheme(TerminalColors? colors = null, string? reportedScheme = null, IReadOnlyDictionary<string, string?>? env = null)
    {
        if (colors?.Background is { } bg) return ThemeSystem.TerminalAppearance(bg, colors.Foreground);
        return reportedScheme ?? DetectColorFgBgTheme(env) ?? "dark";
    }

    public static string GetTerminalTheme() => DetectTerminalTheme(_terminalColorsState, _terminalColorScheme);

    public static void InitTheme(string? themeName = null, bool enableWatcher = false)
    {
        var name = themeName ?? SystemThemeName;
        _currentThemeName = name;
        try
        {
            _globalTheme = LoadTheme(name);
            if (enableWatcher) StartThemeWatcher();
        }
        catch
        {
            _currentThemeName = SystemThemeName;
            _globalTheme = LoadTheme(SystemThemeName);
        }
    }

    public static (bool Success, string? Error) SetTheme(string name, bool enableWatcher = false)
    {
        _currentThemeName = name;
        try
        {
            _globalTheme = LoadTheme(name);
            if (enableWatcher) StartThemeWatcher();
            _onThemeChange?.Invoke();
            return (true, null);
        }
        catch (Exception ex)
        {
            _currentThemeName = SystemThemeName;
            _globalTheme = LoadTheme(SystemThemeName);
            return (false, ex.Message);
        }
    }

    public static void SetThemeInstance(Theme themeInstance)
    {
        _globalTheme = themeInstance;
        _currentThemeName = "<in-memory>";
        StopThemeWatcher();
        _onThemeChange?.Invoke();
    }

    public static void OnThemeChange(Action callback) => _onThemeChange = callback;

    private static void StartThemeWatcher()
    {
        StopThemeWatcher();
        if (string.IsNullOrEmpty(_currentThemeName) || _currentThemeName is "dark" or "light" or SystemThemeName) return;
        var customThemesDir = GetCustomThemesDir();
        var watchedThemeName = _currentThemeName!;
        var themeFile = Path.Combine(customThemesDir, $"{watchedThemeName}.json");
        if (!File.Exists(themeFile)) return;
        try
        {
            Directory.CreateDirectory(customThemesDir);
            var watcher = new FileSystemWatcher(customThemesDir)
            {
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.Size | NotifyFilters.CreationTime,
            };
            watcher.Changed += (_, e) => { if (e.Name == $"{watchedThemeName}.json") ScheduleThemeReload(watchedThemeName, themeFile); };
            watcher.Created += (_, e) => { if (e.Name == $"{watchedThemeName}.json") ScheduleThemeReload(watchedThemeName, themeFile); };
            watcher.Renamed += (_, e) => { if (e.OldName == $"{watchedThemeName}.json" && File.Exists(themeFile)) ScheduleThemeReload(watchedThemeName, themeFile); };
            watcher.Error += (_, _) => { try { watcher.Dispose(); } catch { } };
            watcher.EnableRaisingEvents = true;
            _themeWatcher = watcher;
        }
        catch { }
    }

    private static void ScheduleThemeReload(string watchedThemeName, string themeFile)
    {
        _themeReloadDue = DateTime.UtcNow.AddMilliseconds(100);
        _themeReloadTimer ??= new System.Threading.Timer(_ => ReloadThemeTimer(watchedThemeName, themeFile), null, 100, Timeout.Infinite);
        _themeReloadTimer.Change(100, Timeout.Infinite);
    }

    private static void ReloadThemeTimer(string watchedThemeName, string themeFile)
    {
        if (_currentThemeName != watchedThemeName) return;
        if (!File.Exists(themeFile)) return;
        try
        {
            var reloaded = LoadThemeFromPath(themeFile);
            var index = RegisteredThemes.FindIndex(t => t.Key == watchedThemeName);
            if (index >= 0) RegisteredThemes[index] = new(watchedThemeName, reloaded);
            else RegisteredThemes.Add(new(watchedThemeName, reloaded));
            _globalTheme = reloaded;
            _onThemeChange?.Invoke();
        }
        catch { }
    }

    public static void StopThemeWatcher()
    {
        _themeReloadTimer?.Dispose();
        _themeReloadTimer = null;
        try { _themeWatcher?.Dispose(); } catch { }
        _themeWatcher = null;
    }

    public static Theme RequireTheme()
    {
        if (_globalTheme is null) throw new InvalidOperationException("Theme not initialized. Call initTheme() first.");
        return _globalTheme;
    }

    public static Dictionary<string, string> GetResolvedThemeColors(string? themeName = null)
    {
        var theme = LoadTheme(themeName ?? _currentThemeName ?? SystemThemeName);
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (token, color) in theme.Colors) result[token] = ThemeColors.ColorToHex(color);
        return result;
    }

    public static bool IsLightTheme(string? themeName = null) =>
        LoadTheme(themeName ?? _currentThemeName ?? SystemThemeName).Appearance == "light";

    public static ThemeExportColors GetThemeExportColors(string? themeName = null)
    {
        var name = themeName ?? _currentThemeName ?? SystemThemeName;
        if (name == SystemThemeName) return new ThemeExportColors(null, null, null);
        try
        {
            var themeJson = LoadThemeJson(name);
            if (themeJson["export"] is not JsonObject exportSection) return new ThemeExportColors(null, null, null);
            var varsObj = themeJson["vars"] as JsonObject;
            var vars = ReadVars(varsObj);
            string? Resolve(JsonNode? value)
            {
                if (value is null) return null;
                var c = NodeToColorValue(value);
                var resolved = ResolveVarRefs(c, vars);
                if (resolved.IsNumber)
                    return ThemeColors.ColorToHex(ThemeColors.IndexedColor(resolved.NumberValue!.Value));
                var str = resolved.StringValue ?? "";
                if (str.Length == 0) return null;
                if (System.Text.RegularExpressions.Regex.IsMatch(str, @"^okhsl\(", System.Text.RegularExpressions.RegexOptions.IgnoreCase))
                    return ThemeColors.ColorToHex(ThemeColors.ParseColor(str));
                return str;
            }
            return new ThemeExportColors(
                Resolve(exportSection["pageBg"]),
                Resolve(exportSection["cardBg"]),
                Resolve(exportSection["infoBg"]));
        }
        catch
        {
            return new ThemeExportColors(null, null, null);
        }
    }
}
