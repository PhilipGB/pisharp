namespace PiSharp.Core.Extensions;

/// <summary>No-op UI context used in print/JSON/headless modes.</summary>
public sealed class HeadlessExtensionUiContext : IExtensionUiContext
{
    public Task<string?> SelectAsync(string title, IReadOnlyList<string> choices, ExtensionUiDialogOptions? options = null) => Task.FromResult<string?>(null);
    public Task<bool> ConfirmAsync(string title, string message, ExtensionUiDialogOptions? options = null) => Task.FromResult(false);
    public Task<string?> InputAsync(string title, string? placeholder = null, ExtensionUiDialogOptions? options = null) => Task.FromResult<string?>(null);
    public Task<string?> EditorAsync(string title, string? prefill = null) => Task.FromResult<string?>(null);
    public void Notify(string message, string? type = null) { }
    public Action OnTerminalInput(Action<string> handler) => () => { };
    public void SetStatus(string key, string? text) { }
    public void SetWorkingMessage(string? message = null) { }
    public void SetWorkingVisible(bool visible) { }
    public void SetWorkingIndicator(object? options = null) { }
    public void SetHiddenThinkingLabel(string? label = null) { }
    public void SetWidget(string key, object? content, ExtensionWidgetOptions? options = null) { }
    public void SetFooter(object? factory = null) { }
    public void SetHeader(object? factory = null) { }
    public void SetTitle(string title) { }
    public Task<object?> CustomAsync() => Task.FromResult<object?>(null);
    public void PasteToEditor(string text) { }
    public void SetEditorText(string text) { }
    public string GetEditorText() => "";
    public void AddAutocompleteProvider(object? factory) { }
    public void SetEditorComponent(object? factory) { }
    public object? GetEditorComponent() => null;
    public IReadOnlyList<ExtensionThemeInfo> GetAllThemes() => Array.Empty<ExtensionThemeInfo>();
    public object? GetTheme(string name) => null;
    public ExtensionThemeSwitchResult SetTheme(string theme) => new(false, "UI not available");
    public bool GetToolsExpanded() => false;
    public void SetToolsExpanded(bool expanded) { }
}
