using PiSharp.Core.Config;

namespace PiSharp.Core.Themes;

public interface IThemeControllerUi
{
    void Invalidate();
    void RequestRender();
    void SetTerminalColorSchemeNotifications(bool enabled);
    Action OnTerminalColorSchemeChange(Action<string> listener);
    Task<TerminalColors> QueryTerminalColorsAsync(int timeoutMs, Action<TerminalColors>? onLateReply);
}

/// <summary>Applies the theme setting and keeps it in sync with the terminal colors and appearance reports.</summary>
public sealed class InteractiveThemeController
{
    private const int TerminalQueryTimeoutMs = 100;

    private readonly IThemeControllerUi _ui;
    private readonly Func<SettingsManager> _getSettingsManager;
    private readonly Action<string> _showError;
    private readonly Action _onChanged;
    private string? _currentThemeSetting;
    private TerminalColors? _terminalColors;
    private string? _activeThemeName;
    private bool _autoSyncEnabled;
    private Action? _unsubscribeColorScheme;
    private Task _terminalColorQuery = Task.CompletedTask;

    public InteractiveThemeController(
        IThemeControllerUi ui,
        Func<SettingsManager> getSettingsManager,
        Action<string> showError,
        Action onChanged,
        string? initialThemeSetting = null)
    {
        _ui = ui;
        _getSettingsManager = getSettingsManager;
        _showError = showError;
        _onChanged = onChanged;
        _currentThemeSetting = initialThemeSetting;
        _activeThemeName = ResolveThemeName();
        ThemeLibrary.MarkTerminalColorsPending();
        ThemeLibrary.InitTheme(_activeThemeName, true);
        BindTerminalColorSchemeListener();
    }

    public static async Task RequestTerminalColors(IThemeControllerUi ui, Action<TerminalColors> apply)
    {
        TerminalColors colors;
        try
        {
            colors = await ui.QueryTerminalColorsAsync(TerminalQueryTimeoutMs, apply);
        }
        catch
        {
            colors = new TerminalColors();
        }
        apply(colors);
    }

    private static bool SameRgb(RgbColor? a, RgbColor? b)
    {
        if (a is null || b is null) return a is null && b is null;
        return a.Value.R == b.Value.R && a.Value.G == b.Value.G && a.Value.B == b.Value.B;
    }

    private static bool SameTerminalColors(TerminalColors a, TerminalColors b)
    {
        if (!SameRgb(a.Foreground, b.Foreground) || !SameRgb(a.Background, b.Background)) return false;
        if (ReferenceEquals(a.Palette, b.Palette)) return true;
        if (a.Palette is null || b.Palette is null || a.Palette.Length != b.Palette.Length) return false;
        for (var i = 0; i < a.Palette.Length; i++)
            if (!SameRgb(a.Palette[i], b.Palette[i])) return false;
        return true;
    }

    public void RebindTui()
    {
        _unsubscribeColorScheme?.Invoke();
        BindTerminalColorSchemeListener();
        _ui.SetTerminalColorSchemeNotifications(_autoSyncEnabled);
    }

    public void ApplyFromSettings()
    {
        var themeSetting = GetThemeSetting();
        var themeName = ResolveThemeName();
        SetAutoSync(ThemeLibrary.ParseAutoThemeSetting(themeSetting) is not null || themeName == ThemeLibrary.SystemThemeName);
        ApplyThemeName(themeName, showError: themeSetting is not null);
        QueryTerminalColors();
    }

    public Task WaitForTerminalColors() => _terminalColorQuery;

    public string? GetThemeSelection() => _currentThemeSetting ?? _getSettingsManager().GetThemeSetting() ?? _activeThemeName;

    public (bool Success, string? Error) SetThemeName(string themeName, bool showError = false)
    {
        SetAutoSync(themeName == ThemeLibrary.SystemThemeName);
        var result = ApplyThemeName(themeName, showError);
        if (result.Success) _currentThemeSetting = themeName;
        return result;
    }

    public void SetThemeSetting(string themeSetting)
    {
        _currentThemeSetting = themeSetting;
        ApplyFromSettings();
    }

    public (bool Success, string? Error) SetThemeInstance(Theme themeInstance)
    {
        SetAutoSync(false);
        ThemeLibrary.SetThemeInstance(themeInstance);
        _activeThemeName = "<in-memory>";
        NotifyChanged();
        return (true, null);
    }

    public void Preview(string themeSettingOrName)
    {
        var themeName = ThemeLibrary.ResolveThemeSetting(themeSettingOrName, ThemeLibrary.GetTerminalTheme()) ?? _activeThemeName;
        if (themeName is null) return;
        ThemeLibrary.SetTheme(themeName, true);
        _ui.Invalidate();
        _ui.RequestRender();
    }

    public void DisableAutoSync() => SetAutoSync(false);

    public void Dispose()
    {
        SetAutoSync(false);
        _unsubscribeColorScheme?.Invoke();
        _unsubscribeColorScheme = null;
    }

    public string GetTerminalTheme() => ThemeLibrary.GetTerminalTheme();

    private string? GetThemeSetting() => _currentThemeSetting ?? _getSettingsManager().GetThemeSetting();

    private string ResolveThemeName() =>
        ThemeLibrary.ResolveThemeSetting(GetThemeSetting(), ThemeLibrary.GetTerminalTheme()) ?? ThemeLibrary.SystemThemeName;

    private (bool Success, string? Error) ApplyThemeName(string themeName, bool showError = false)
    {
        var result = ThemeLibrary.SetTheme(themeName, true);
        _activeThemeName = result.Success ? themeName : ThemeLibrary.SystemThemeName;
        NotifyChanged();
        if (!result.Success && showError)
            _showError($"Failed to load theme \"{themeName}\": {result.Error}\nFell back to the system theme.");
        return result;
    }

    private void QueryTerminalColors()
    {
        _terminalColorQuery = RequestTerminalColors(_ui, ApplyTerminalColors);
    }

    private void ApplyTerminalColors(TerminalColors reported)
    {
        var previous = _terminalColors;
        var next = new TerminalColors
        {
            Foreground = reported.Foreground ?? previous?.Foreground,
            Background = reported.Background ?? previous?.Background,
            Palette = reported.Palette ?? previous?.Palette,
        };
        if (previous is not null && SameTerminalColors(previous, next)) return;
        _terminalColors = next;
        ThemeLibrary.SetTerminalColors(next);
        ReapplyForTerminal();
        _ui.Invalidate();
        _ui.RequestRender();
    }

    private void ReapplyForTerminal()
    {
        if (_activeThemeName == "<in-memory>") return;
        var themeName = ResolveThemeName();
        if (themeName == ThemeLibrary.SystemThemeName || themeName != _activeThemeName)
            ApplyThemeName(themeName);
    }

    private void SetAutoSync(bool enabled)
    {
        if (_autoSyncEnabled == enabled) return;
        _autoSyncEnabled = enabled;
        _ui.SetTerminalColorSchemeNotifications(enabled);
    }

    private void BindTerminalColorSchemeListener()
    {
        _unsubscribeColorScheme = _ui.OnTerminalColorSchemeChange(ApplyTerminalColorSchemeChange);
    }

    private void ApplyTerminalColorSchemeChange(string terminalTheme)
    {
        if (!_autoSyncEnabled) return;
        var previous = ThemeLibrary.GetTerminalTheme();
        ThemeLibrary.SetTerminalColorScheme(terminalTheme);
        if (ThemeLibrary.GetTerminalTheme() != previous) ReapplyForTerminal();
        QueryTerminalColors();
    }

    private void NotifyChanged()
    {
        _ui.Invalidate();
        _onChanged();
    }
}
