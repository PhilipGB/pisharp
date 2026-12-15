using System.Text.Json.Nodes;
using PiSharp.Core.Json;

namespace PiSharp.Core.Extensions;

public sealed class ExtensionUiDialogOptions
{
    public double? TimeoutMs { get; init; }
    public CancellationToken Cancellation { get; init; }
}

public sealed class ExtensionWidgetOptions
{
    public string? Placement { get; init; }
}

public sealed record ExtensionThemeInfo(string Name, string? Path);

public sealed record ExtensionThemeSwitchResult(bool Success, string? Error = null);

public interface IExtensionUiContext
{
    Task<string?> SelectAsync(string title, IReadOnlyList<string> choices, ExtensionUiDialogOptions? options = null);
    Task<bool> ConfirmAsync(string title, string message, ExtensionUiDialogOptions? options = null);
    Task<string?> InputAsync(string title, string? placeholder = null, ExtensionUiDialogOptions? options = null);
    Task<string?> EditorAsync(string title, string? prefill = null);
    void Notify(string message, string? type = null);
    Action OnTerminalInput(Action<string> handler);
    void SetStatus(string key, string? text);
    void SetWorkingMessage(string? message = null);
    void SetWorkingVisible(bool visible);
    void SetWorkingIndicator(object? options = null);
    void SetHiddenThinkingLabel(string? label = null);
    void SetWidget(string key, object? content, ExtensionWidgetOptions? options = null);
    void SetFooter(object? factory = null);
    void SetHeader(object? factory = null);
    void SetTitle(string title);
    Task<object?> CustomAsync();
    void PasteToEditor(string text);
    void SetEditorText(string text);
    string GetEditorText();
    void AddAutocompleteProvider(object? factory);
    void SetEditorComponent(object? factory);
    object? GetEditorComponent();
    IReadOnlyList<ExtensionThemeInfo> GetAllThemes();
    object? GetTheme(string name);
    ExtensionThemeSwitchResult SetTheme(string theme);
    bool GetToolsExpanded();
    void SetToolsExpanded(bool expanded);
}

/// <summary>
/// Extension UI context used in RPC mode: dialog methods emit <c>extension_ui_request</c> records and
/// wait for matching <c>extension_ui_response</c> input; fire-and-forget methods emit records only.
/// </summary>
public sealed class RpcExtensionUiContext : IExtensionUiContext
{
    private sealed class PendingEntry
    {
        public required TaskCompletionSource<JsonObject?> Completion { get; init; }
        public required Action<JsonObject?> Complete { get; init; }
    }

    private readonly Action<JsonObject> _output;
    private readonly Func<string> _idFactory;
    private readonly object _lock = new();
    private readonly Dictionary<string, PendingEntry> _pending = new(StringComparer.Ordinal);

    public RpcExtensionUiContext(Action<JsonObject> output, Func<string>? idFactory = null)
    {
        _output = output;
        _idFactory = idFactory ?? (() => Guid.NewGuid().ToString());
    }

    private string NextId() => _idFactory();

    private Task<T> CreateDialogAsync<T>(
        ExtensionUiDialogOptions? options,
        T defaultValue,
        string method,
        Action<JsonObject> addFields,
        Func<JsonObject, T> parseResponse)
    {
        if (options is not null && options.Cancellation.IsCancellationRequested)
            return Task.FromResult(defaultValue);
        var id = NextId();
        var completion = new TaskCompletionSource<JsonObject?>(TaskCreationOptions.RunContinuationsAsynchronously);
        Timer? timer = null;
        CancellationTokenRegistration registration = default;
        PendingEntry? entry = null;

        void Cleanup()
        {
            timer?.Dispose();
            registration.Dispose();
        }

        void Complete(JsonObject? response)
        {
            PendingEntry? removed;
            lock (_lock)
            {
                if (!_pending.Remove(id, out removed)) return;
            }
            Cleanup();
            removed.Completion.TrySetResult(response);
        }

        entry = new PendingEntry { Completion = completion, Complete = Complete };
        lock (_lock) _pending[id] = entry;
        var request = new JsonObject
        {
            ["type"] = "extension_ui_request",
            ["id"] = id,
            ["method"] = method,
        };
        addFields(request);
        if (options?.TimeoutMs is double timeoutMs && !double.IsNaN(timeoutMs))
        {
            request["timeout"] = timeoutMs;
            if (timeoutMs != 0)
            {
                var delay = timeoutMs > 0 ? (int)Math.Min(int.MaxValue, Math.Ceiling(timeoutMs)) : 1;
                if (delay < 1) delay = 1;
                timer = new Timer(_ => Complete(null), null, delay, Timeout.Infinite);
            }
        }
        if (options is not null && options.Cancellation.CanBeCanceled)
        {
            try
            {
                registration = options.Cancellation.Register(() => Complete(null));
            }
            catch (ObjectDisposedException)
            {
                Complete(null);
            }
        }
        if (completion.Task.IsCompleted) return Task.FromResult(defaultValue);
        try
        {
            _output(request);
        }
        catch
        {
            Complete(null);
            throw;
        }
        return AwaitDialog(completion.Task, defaultValue, parseResponse);

        static async Task<T> AwaitDialog(Task<JsonObject?> task, T fallback, Func<JsonObject, T> parse)
        {
            var response = await task.ConfigureAwait(false);
            return response is null ? fallback : parse(response);
        }
    }

    private static string? ParseValue(JsonObject response)
    {
        if (response.TryGetPropertyValue("cancelled", out var cancelled) && cancelled is JsonValue cv &&
            cv.TryGetValue<bool>(out var cancelledBool) && cancelledBool)
            return null;
        if (response.TryGetPropertyValue("value", out var value) && value is JsonValue vv && vv.TryGetValue<string>(out var text))
            return text;
        return null;
    }

    private static bool ParseConfirmed(JsonObject response)
    {
        if (response.TryGetPropertyValue("cancelled", out var cancelled) && cancelled is JsonValue cv &&
            cv.TryGetValue<bool>(out var cancelledBool) && cancelledBool)
            return false;
        if (response.TryGetPropertyValue("confirmed", out var confirmed) && confirmed is JsonValue bv &&
            bv.TryGetValue<bool>(out var value))
            return value;
        return false;
    }

    public Task<string?> SelectAsync(string title, IReadOnlyList<string> choices, ExtensionUiDialogOptions? options = null)
    {
        return CreateDialogAsync(options, null, "select", request =>
        {
            request["title"] = title;
            request["options"] = new JsonArray(choices.Select(o => (JsonNode?)JsonValue.Create(o)).ToArray());
        }, ParseValue);
    }

    public Task<bool> ConfirmAsync(string title, string message, ExtensionUiDialogOptions? options = null)
    {
        return CreateDialogAsync(options, false, "confirm", request =>
        {
            request["title"] = title;
            request["message"] = message;
        }, ParseConfirmed);
    }

    public Task<string?> InputAsync(string title, string? placeholder = null, ExtensionUiDialogOptions? options = null)
    {
        return CreateDialogAsync(options, null, "input", request =>
        {
            request["title"] = title;
            if (placeholder is not null) request["placeholder"] = placeholder;
        }, ParseValue);
    }

    public Task<string?> EditorAsync(string title, string? prefill = null)
    {
        return CreateDialogAsync(null, null, "editor", request =>
        {
            request["title"] = title;
            if (prefill is not null) request["prefill"] = prefill;
        }, ParseValue);
    }

    public void Notify(string message, string? type = null)
    {
        var request = new JsonObject
        {
            ["type"] = "extension_ui_request",
            ["id"] = NextId(),
            ["method"] = "notify",
            ["message"] = message,
        };
        if (type is not null) request["notifyType"] = type;
        _output(request);
    }

    public Action OnTerminalInput(Action<string> handler) => () => { };

    public void SetStatus(string key, string? text)
    {
        var request = new JsonObject
        {
            ["type"] = "extension_ui_request",
            ["id"] = NextId(),
            ["method"] = "setStatus",
            ["statusKey"] = key,
        };
        if (text is not null) request["statusText"] = text;
        _output(request);
    }

    public void SetWorkingMessage(string? message = null) { }
    public void SetWorkingVisible(bool visible) { }
    public void SetWorkingIndicator(object? options = null) { }
    public void SetHiddenThinkingLabel(string? label = null) { }

    public void SetWidget(string key, object? content, ExtensionWidgetOptions? options = null)
    {
        if (content is null)
        {
            // Clearing an existing widget.
        }
        else if (content is string)
        {
            return;
        }
        else if (content is IEnumerable<string> lines)
        {
            content = lines.ToList();
        }
        else if (content is IEnumerable<object?> objects and not JsonNode)
        {
            content = objects.ToList();
        }
        else
        {
            // Component factories are ignored in RPC mode.
            return;
        }
        var request = new JsonObject
        {
            ["type"] = "extension_ui_request",
            ["id"] = NextId(),
            ["method"] = "setWidget",
            ["widgetKey"] = key,
        };
        if (content is IEnumerable<string> lineList)
            request["widgetLines"] = new JsonArray(lineList.Select(line => (JsonNode?)JsonValue.Create(line)).ToArray());
        else if (content is IEnumerable<object?> objectLines)
            request["widgetLines"] = new JsonArray(objectLines.Select(ToNode).ToArray());
        if (options?.Placement is not null) request["widgetPlacement"] = options.Placement;
        _output(request);
    }

    private static JsonNode? ToNode(object? value) => value switch
    {
        null => null,
        JsonNode node => node.DeepClone(),
        string s => JsonValue.Create(s),
        bool b => JsonValue.Create(b),
        int i => JsonValue.Create((double)i),
        long l => JsonValue.Create((double)l),
        double d => JsonValue.Create(d),
        _ => JsonValue.Create(Convert.ToString(value, System.Globalization.CultureInfo.InvariantCulture)),
    };

    public void SetFooter(object? factory = null) { }
    public void SetHeader(object? factory = null) { }

    public void SetTitle(string title)
    {
        _output(new JsonObject
        {
            ["type"] = "extension_ui_request",
            ["id"] = NextId(),
            ["method"] = "setTitle",
            ["title"] = title,
        });
    }

    public Task<object?> CustomAsync() => Task.FromResult<object?>(null);

    public void PasteToEditor(string text) => SetEditorText(text);

    public void SetEditorText(string text)
    {
        _output(new JsonObject
        {
            ["type"] = "extension_ui_request",
            ["id"] = NextId(),
            ["method"] = "set_editor_text",
            ["text"] = text,
        });
    }

    public string GetEditorText() => "";
    public void AddAutocompleteProvider(object? factory) { }
    public void SetEditorComponent(object? factory) { }
    public object? GetEditorComponent() => null;
    public IReadOnlyList<ExtensionThemeInfo> GetAllThemes() => Array.Empty<ExtensionThemeInfo>();
    public object? GetTheme(string name) => null;
    public ExtensionThemeSwitchResult SetTheme(string theme) => new(false, "Theme switching not supported in RPC mode");
    public bool GetToolsExpanded() => false;
    public void SetToolsExpanded(bool expanded) { }

    /// <summary>Handles an <c>extension_ui_response</c> input record. Unknown ids are ignored.</summary>
    public void HandleResponse(JsonObject response)
    {
        var id = PiJson.Str(response, "id");
        if (string.IsNullOrEmpty(id)) return;
        PendingEntry? entry;
        lock (_lock) _pending.TryGetValue(id, out entry);
        entry?.Complete(response);
    }
}
