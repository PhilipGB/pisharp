using System.Collections.Concurrent;
using System.Text;
using System.Text.Json.Nodes;
using PiSharp.Cli.Cli;
using PiSharp.Core.Config;
using PiSharp.Core;
using PiSharp.Core.Extensions;
using PiSharp.Core.Json;
using PiSharp.Core.Mcp;
using PiSharp.Core.Models;
using PiSharp.Core.Paths;
using PiSharp.Core.Providers;
using PiSharp.Core.Session;
using PiSharp.Core.Themes;
using PiSharp.Core.Terminal;
using PiSharp.Tui;

namespace PiSharp.Cli;

public static class InteractiveMode
{
    private sealed class QueuedTerminal : ITerminal
    {
        private readonly ProcessTerminal _inner = new();
        public ConcurrentQueue<string> Input { get; } = new();
        public ConcurrentQueue<bool> Resizes { get; } = new();
        public int Columns => _inner.Columns;
        public int Rows => _inner.Rows;
        public bool KittyProtocolActive => _inner.KittyProtocolActive;
        public void Start(Action<string> onInput, Action onResize)
        {
            _inner.Start(d => Input.Enqueue(d), () => { Resizes.Enqueue(true); onResize(); });
        }
        public void Stop() => _inner.Stop();
        public void Write(string data) => _inner.Write(data);
        public void MoveBy(int lines) => _inner.MoveBy(lines);
        public void HideCursor() => _inner.HideCursor();
        public void ShowCursor() => _inner.ShowCursor();
        public void ClearLine() => _inner.ClearLine();
        public void ClearFromCursor() => _inner.ClearFromCursor();
        public void ClearScreen() => _inner.ClearScreen();
        public void SetTitle(string title) => _inner.SetTitle(title);
        public void SetProgress(bool active) => _inner.SetProgress(active);
        public void SetProgramStatus(string status) => _inner.SetProgramStatus(status);
        public Task DrainInput(int maxMs = 1000, int idleMs = 50) => _inner.DrainInput(maxMs, idleMs);
    }

    private sealed class FooterComponent : ComponentBase
    {
        private readonly Func<FooterStats> _stats;
        public FooterComponent(Func<FooterStats> stats) { _stats = stats; }
        public override IReadOnlyList<string> Render(int width) => InteractiveFooter.Render(width, _stats());
    }

    private sealed class ToolRowComponent : Container
    {
        private readonly IToolRenderer _renderer;
        private readonly ToolRenderContext _context;
        private IComponent? _callComponent;
        private IComponent? _resultComponent;
        public bool Expanded { get; private set; }
        public ToolRowComponent(IToolRenderer renderer, JsonNode? args, string cwd, string toolCallId)
        {
            _renderer = renderer;
            _context = new ToolRenderContext
            {
                Args = args, Cwd = cwd, ToolCallId = toolCallId, State = new Dictionary<string, object?>(),
                ArgsComplete = true, ExecutionStarted = true, OutputPad = 1,
            };
            _callComponent = _renderer.RenderCall(args, InteractiveTheme.T, _context);
            AddChild(_callComponent);
        }
        public void SetExpanded(bool expanded)
        {
            Expanded = expanded;
            _context.Expanded = expanded;
            if (_callComponent is not null) _callComponent = _renderer.RenderCall(_context.Args, InteractiveTheme.T, _context);
        }
        public void UpdateResult(JsonNode? result, bool isError, bool isPartial, double? durationMs)
        {
            _context.LastComponent = _resultComponent;
            _context.IsError = isError;
            _context.IsPartial = isPartial;
            _context.DurationMs = durationMs;
            _resultComponent = _renderer.RenderResult(result, new ToolRenderResultOptions { Expanded = Expanded, IsPartial = isPartial }, InteractiveTheme.T, _context);
            Children.Clear();
            if (_callComponent is not null) Children.Add(_callComponent);
            Children.Add(_resultComponent);
        }
    }

    private sealed class TuiExtensionUiContext : IExtensionUiContext
    {
        private readonly Action<Action> _post;
        private readonly Action _refresh;
        private readonly ITui _tui;
        private readonly Action _focusEditor;
        private readonly Dictionary<string, string> _statuses = new(StringComparer.Ordinal);
        private readonly Dictionary<string, string> _widgets = new(StringComparer.Ordinal);
        private readonly Dictionary<string, object?> _dialogs = new(StringComparer.Ordinal);
        private readonly List<Action<string>> _terminalInputHandlers = new();
        public TuiExtensionUiContext(ITui tui, Action<Action> post, Action focusEditor, Action refresh)
        { _tui = tui; _post = post; _focusEditor = focusEditor; _refresh = refresh; }
        public IReadOnlyDictionary<string, string> Statuses => _statuses;
        private Task<T> ShowDialogAsync<T>(IComponent component, OverlayOptions options, Action<Action<T?>> wire)
        {
            var tcs = new TaskCompletionSource<T?>(TaskCreationOptions.RunContinuationsAsynchronously);
            _post(() =>
            {
                var handle = _tui.ShowOverlay(component, options);
                wire(value =>
                {
                    handle.Hide();
                    _focusEditor();
                    tcs.TrySetResult(value);
                });
                _refresh();
                _tui.RenderNow();
            });
            return AwaitResultAsync();
            async Task<T> AwaitResultAsync()
            {
                if (options is not null && typeof(T) == typeof(string))
                {
                    // no timeout handling here
                }
                var result = await tcs.Task.ConfigureAwait(false);
                return result is null ? default! : result;
            }
        }
        public Task<string?> SelectAsync(string title, IReadOnlyList<string> choices, ExtensionUiDialogOptions? options = null)
        {
            var theme = InteractiveTheme.GetSelectListTheme();
            var items = choices.Select((c, i) => new SelectItem { Value = i.ToString(), Label = c }).ToList();
            var tcs = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
            _post(() =>
            {
                var list = new SelectList(items, Math.Min(10, Math.Max(3, items.Count)), theme);
                var border = new DynamicBorder();
                var container = new Container();
                container.AddChild(new Text(title, 1, 0));
                container.AddChild(border);
                container.AddChild(list);
                container.AddChild(border);
                var handle = _tui.ShowOverlay(container, new OverlayOptions { Anchor = "center", Width = Math.Min(70, Math.Max(30, _tui.Terminal.Columns - 4)), MarginAll = 1 });
                void Close(string? value) { handle.Hide(); _focusEditor(); tcs.TrySetResult(value); _refresh(); _tui.RenderNow(); }
                list.OnSelect = item => Close(choices[int.Parse(item.Value)]);
                list.OnCancel = () => Close(null);
                _refresh(); _tui.RenderNow();
                if (options?.TimeoutMs is double ms && ms > 0)
                    _ = Task.Delay((int)Math.Min(int.MaxValue, ms)).ContinueWith(_ => _post(() => { if (!tcs.Task.IsCompleted) Close(null); }));
            });
            return tcs.Task;
        }
        public Task<bool> ConfirmAsync(string title, string message, ExtensionUiDialogOptions? options = null)
        {
            var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            _post(() =>
            {
                var list = new SelectList(new[] { new SelectItem { Value = "yes", Label = "Yes" }, new SelectItem { Value = "no", Label = "No" } }, 2, InteractiveTheme.GetSelectListTheme());
                var container = new Container();
                container.AddChild(new Text($"{title}\n{message}", 1, 0));
                container.AddChild(new DynamicBorder());
                container.AddChild(list);
                container.AddChild(new DynamicBorder());
                var handle = _tui.ShowOverlay(container, new OverlayOptions { Anchor = "center", Width = Math.Min(70, Math.Max(30, _tui.Terminal.Columns - 4)), MarginAll = 1 });
                void Close(bool v) { handle.Hide(); _focusEditor(); tcs.TrySetResult(v); _refresh(); _tui.RenderNow(); }
                list.OnSelect = item => Close(item.Value == "yes");
                list.OnCancel = () => Close(false);
                _refresh(); _tui.RenderNow();
            });
            return tcs.Task;
        }
        public Task<string?> InputAsync(string title, string? placeholder = null, ExtensionUiDialogOptions? options = null)
        {
            var tcs = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
            _post(() =>
            {
                var input = new Input("> ", placeholder ?? "");
                input.Focused = true;
                var container = new Container();
                container.AddChild(new Text(title, 1, 0));
                container.AddChild(new DynamicBorder());
                container.AddChild(input);
                container.AddChild(new DynamicBorder());
                var handle = _tui.ShowOverlay(container, new OverlayOptions { Anchor = "center", Width = Math.Min(70, Math.Max(30, _tui.Terminal.Columns - 4)), MarginAll = 1 });
                void Close(string? v) { input.OnSubmit = null; input.OnEscape = null; handle.Hide(); _focusEditor(); tcs.TrySetResult(v); _refresh(); _tui.RenderNow(); }
                input.OnSubmit = v => Close(v);
                input.OnEscape = () => Close(null);
                _refresh(); _tui.RenderNow();
            });
            return tcs.Task;
        }
        public Task<string?> EditorAsync(string title, string? prefill = null)
        {
            var tcs = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
            _post(() =>
            {
                var editor = new Editor(_tui, s => InteractiveTheme.T.Fg("borderMuted", s), 1);
                editor.SetText(prefill ?? "");
                editor.Focused = true;
                var container = new Container();
                container.AddChild(new Text(title, 1, 0));
                container.AddChild(editor);
                var handle = _tui.ShowOverlay(container, new OverlayOptions { Anchor = "center", Width = Math.Min(80, Math.Max(40, _tui.Terminal.Columns - 4)), MarginAll = 1 });
                void Close(string? v) { editor.OnSubmit = null; handle.Hide(); _focusEditor(); tcs.TrySetResult(v); _refresh(); _tui.RenderNow(); }
                editor.OnSubmit = v => Close(v);
                _refresh(); _tui.RenderNow();
            });
            return tcs.Task;
        }
        public void Notify(string message, string? type = null) => _post(() => { _refresh(); });
        public Action OnTerminalInput(Action<string> handler)
        {
            _terminalInputHandlers.Add(handler);
            return () => _terminalInputHandlers.Remove(handler);
        }
        public bool HandleTerminalInput(string data)
        {
            foreach (var h in _terminalInputHandlers.ToList()) h(data);
            return _terminalInputHandlers.Count > 0;
        }
        public void SetStatus(string key, string? text)
        {
            if (text is null) _statuses.Remove(key); else _statuses[key] = text;
            _refresh();
        }
        public void SetWorkingMessage(string? message = null) { }
        public void SetWorkingVisible(bool visible) { }
        public void SetWorkingIndicator(object? options = null) { }
        public void SetHiddenThinkingLabel(string? label = null) { }
        public void SetWidget(string key, object? content, ExtensionWidgetOptions? options = null)
        {
            if (content is null) _widgets.Remove(key);
            else if (content is string s) _widgets[key] = s;
            else _widgets[key] = content.ToString() ?? "";
            _refresh();
        }
        public void SetFooter(object? factory = null) { }
        public void SetHeader(object? factory = null) { }
        public void SetTitle(string title) => _tui.Terminal.SetTitle(title);
        public Task<object?> CustomAsync() => Task.FromResult<object?>(null);
        public void PasteToEditor(string text) { var ed = _tui.GetFocusedComponent() as Editor; if (ed is not null) ed.InsertTextAtCursor(text); }
        public void SetEditorText(string text) { var ed = _tui.GetFocusedComponent() as Editor; ed?.SetText(text); }
        public string GetEditorText() => (_tui.GetFocusedComponent() as Editor)?.GetText() ?? "";
        public void AddAutocompleteProvider(object? factory) { }
        public void SetEditorComponent(object? factory) { }
        public object? GetEditorComponent() => null;
        public IReadOnlyList<ExtensionThemeInfo> GetAllThemes() => ThemeLibrary.GetAvailableThemes().Select(n => new ExtensionThemeInfo(n, null)).ToList();
        public object? GetTheme(string name) => null;
        public ExtensionThemeSwitchResult SetTheme(string theme) { var (ok, err) = ThemeLibrary.SetTheme(theme, false); _refresh(); return new ExtensionThemeSwitchResult(ok, err); }
        public bool GetToolsExpanded() => false;
        public void SetToolsExpanded(bool expanded) { }
    }

    public static async Task<int> RunAsync(AgentSession initialSession, ParsedArgs args, ResourceLoader resources, SettingsManager settings, string? initialMessage = null, List<string>? remainingMessages = null)
    {
        TerminalImage.SetCapabilities(TerminalImage.GetCapabilities());
        var themeSetting = settings.GetTheme() ?? "dark";
        ThemeLibrary.InitTheme(themeSetting, false);
        TuiKeybindings.Set(KeybindingsManager.Create(initialSession.AgentDir));

        var terminal = new QueuedTerminal();
        ITui tui = (args.TuiMode == "fullscreen" || PiJson.Str(settings.Global, "tuiMode") == "fullscreen")
            ? new TuiAltScreen(terminal, showHardwareCursor: false)
            : new TuiMainScreen(terminal, showHardwareCursor: false);
        var session = initialSession;
        var transcript = new Container();
        var editor = new Editor(tui, s => InteractiveTheme.T.Fg("borderMuted", s), 1);
        editor.Focused = true;
        var footer = new FooterComponent(() => BuildFooterStats(session));
        var pendingUiActions = new ConcurrentQueue<Action>();
        void PostToUi(Action action) => pendingUiActions.Enqueue(action);
        var extensionUi = new TuiExtensionUiContext(tui, PostToUi, () => tui.SetFocus(editor), () => { });
        if (session.Extensions is not null && session.Extensions.IsLoaded)
            session.Extensions.AttachSession(session, extensionUi, "tui", true);

        if (tui is TuiAltScreen alt)
        {
            var scroll = new ScrollView(transcript, followEnd: true, primary: true);
            var root = new VStack(null, 0);
            root.AddChild(scroll, new StackEntryOptions { Grow = 1 });
            root.AddChild(editor);
            root.AddChild(footer);
            alt.SetLayoutRoot(root);
        }
        else
        {
            tui.AddChild(transcript);
            tui.AddChild(editor);
            tui.AddChild(footer);
        }
        tui.SetFocus(editor);

        var events = new ConcurrentQueue<JsonObject>();
        var exitRequested = false;
        var exitCode = 0;
        var dirty = true;
        var hideThinking = false;
        var toolsExpanded = false;
        var activeAssistant = new Dictionary<string, AssistantMessageComponent>();
        var activeTools = new Dictionary<string, ToolRowComponent>();
        var activeBash = new Dictionary<string, BashExecutionComponent>();
        var bashDefault = new List<BashExecutionComponent>();
        Action? unsubscribe = null;

        void RequestExit(int code) { exitCode = code; exitRequested = true; dirty = true; }
        void AddComponent(IComponent component) { transcript.AddChild(component); dirty = true; }
        void AddNotice(string text) => AddComponent(new Text(InteractiveTheme.T.Fg("muted", text), 1, 0));
        void AddError(string text) => AddComponent(new Text(InteractiveTheme.T.Fg("error", text), 1, 0));

        void AttachSessionEvents()
        {
            unsubscribe?.Invoke();
            unsubscribe = session.Subscribe(ev => events.Enqueue((JsonObject)ev.DeepClone()));
        }
        AttachSessionEvents();

        void RenderInitialTranscript()
        {
            transcript.Clear();
            activeAssistant.Clear(); activeTools.Clear(); activeBash.Clear(); bashDefault.Clear();
            foreach (var msg in session.Messages)
            {
                var role = PiJson.Str(msg, "role");
                if (role == "user")
                {
                    var texts = (msg["content"] as JsonArray)?.OfType<JsonObject>().Where(b => PiJson.Str(b, "type") == "text").Select(b => PiJson.Str(b, "text") ?? "") ?? Enumerable.Empty<string>();
                    AddComponent(new UserMessageComponent(string.Join("\n", texts)));
                }
                else if (role == "assistant")
                {
                    AddComponent(new AssistantMessageComponent((JsonObject)msg.DeepClone(), hideThinking));
                }
                else if (role == "custom" && msg["display"]?.GetValue<bool>() != false)
                {
                    var text = msg["content"] is JsonValue cv && cv.TryGetValue<string>(out var cs) ? cs : string.Join("\n", (msg["content"] as JsonArray)?.OfType<JsonObject>().Where(b => PiJson.Str(b, "type") == "text").Select(b => PiJson.Str(b, "text") ?? "") ?? Enumerable.Empty<string>());
                    AddComponent(new CustomMessageComponent(PiJson.Str(msg, "customType") ?? "custom", text));
                }
                else if (role == "bashExecution")
                {
                    var comp = new BashExecutionComponent(PiJson.Str(msg, "command") ?? "", tui, PiJson.Bool(msg, "excludeFromContext") == true);
                    comp.AppendOutput(PiJson.Str(msg, "output") ?? "");
                    comp.SetComplete(msg["exitCode"] is JsonValue ev && ev.TryGetValue<int>(out var ec) ? ec : null, PiJson.Bool(msg, "cancelled") == true, PiJson.Str(msg, "fullOutputPath"), PiJson.Str(msg, "fullOutputError"), PiJson.Bool(msg, "truncated") == true);
                    AddComponent(comp);
                }
                else if (role == "toolResult")
                {
                    AddNotice($"[{PiJson.Str(msg, "toolName") ?? "tool"} result]");
                }
            }
        }

        RenderInitialTranscript();
        if (session.Messages.Count == 0)
        {
            var modelText = session.Model is not null ? $"{session.Model.Provider}/{session.Model.Id}" : "no-model";
            AddComponent(new Text(InteractiveTheme.T.Fg("dim", $"Pi {VersionInfo.PiVersion} · {modelText} · {session.Cwd}") + "\n" + InteractiveTheme.T.Fg("dim", "Type /help for commands."), 1, 0));
        }

        void ProcessSessionEvent(JsonObject ev)
        {
            var type = PiJson.Str(ev, "type");
            if (type == "message_start" && ev["message"] is JsonObject msg)
            {
                var role = PiJson.Str(msg, "role");
                if (role == "assistant")
                {
                    var comp = new AssistantMessageComponent((JsonObject)msg.DeepClone(), hideThinking);
                    activeAssistant["current"] = comp;
                    AddComponent(comp);
                }
                else if (role == "user")
                {
                    var texts = (msg["content"] as JsonArray)?.OfType<JsonObject>().Where(b => PiJson.Str(b, "type") == "text").Select(b => PiJson.Str(b, "text") ?? "") ?? Enumerable.Empty<string>();
                    AddComponent(new UserMessageComponent(string.Join("\n", texts)));
                }
                else if (role == "custom" && msg["display"]?.GetValue<bool>() != false)
                {
                    var text = msg["content"] is JsonValue cv && cv.TryGetValue<string>(out var cs) ? cs : string.Join("\n", (msg["content"] as JsonArray)?.OfType<JsonObject>().Where(b => PiJson.Str(b, "type") == "text").Select(b => PiJson.Str(b, "text") ?? "") ?? Enumerable.Empty<string>());
                    AddComponent(new CustomMessageComponent(PiJson.Str(msg, "customType") ?? "custom", text));
                }
                else if (role == "toolResult")
                {
                    // rendered by tool execution events; fallback notice only if no row existed
                    var tcId = PiJson.Str(msg, "toolCallId") ?? "";
                    if (!activeTools.ContainsKey(tcId))
                        AddNotice($"[{PiJson.Str(msg, "toolName") ?? "tool"} result]");
                }
                dirty = true;
            }
            else if (type == "message_update" && ev["message"] is JsonObject upd)
            {
                if (PiJson.Str(upd, "role") == "assistant" && activeAssistant.TryGetValue("current", out var comp))
                {
                    comp.UpdateContent((JsonObject)upd.DeepClone(), true);
                    dirty = true;
                }
            }
            else if (type == "message_end" && ev["message"] is JsonObject ended)
            {
                if (PiJson.Str(ended, "role") == "assistant" && activeAssistant.TryGetValue("current", out var comp))
                {
                    comp.UpdateContent((JsonObject)ended.DeepClone(), false);
                    activeAssistant.Remove("current");
                    dirty = true;
                }
            }
            else if (type == "tool_execution_start")
            {
                var id = PiJson.Str(ev, "toolCallId") ?? Guid.NewGuid().ToString();
                var toolName = PiJson.Str(ev, "toolName") ?? "";
                var toolArgs = ev["args"]?.DeepClone();
                var renderer = ToolRenderers.Get(toolName) ?? new GenericToolRenderer();
                var row = new ToolRowComponent(renderer, toolArgs, session.Cwd, id);
                activeTools[id] = row;
                AddComponent(row);
                dirty = true;
            }
            else if (type == "tool_execution_update")
            {
                var id = PiJson.Str(ev, "toolCallId") ?? "";
                if (activeTools.TryGetValue(id, out var row))
                {
                    row.UpdateResult(ev["partialResult"]?.DeepClone(), PiJson.Bool(ev, "isError") == true, true, null);
                    dirty = true;
                }
            }
            else if (type == "tool_execution_end")
            {
                var id = PiJson.Str(ev, "toolCallId") ?? "";
                if (activeTools.TryGetValue(id, out var row))
                {
                    row.UpdateResult(ev["result"]?.DeepClone(), PiJson.Bool(ev, "isError") == true, false, PiJson.Double(ev, "durationMs"));
                    activeTools.Remove(id);
                    dirty = true;
                }
            }
            else if (type == "bash_execution_update")
            {
                var delta = PiJson.Str(ev, "delta") ?? "";
                var id = PiJson.Str(ev, "id");
                BashExecutionComponent? target = null;
                if (id is not null && activeBash.TryGetValue(id, out var byId)) target = byId;
                else if (bashDefault.Count > 0) target = bashDefault[^1];
                if (target is not null) { target.AppendOutput(delta); dirty = true; }
            }
            else if (type == "thinking_level_changed" || type == "session_info_changed" || type == "agent_settled" || type == "agent_end")
            {
                dirty = true;
            }
            else if (type == "entry_appended")
            {
                dirty = true;
            }
        }

        async Task RunPromptAsync(string text)
        {
            try
            {
                if (session.IsStreaming)
                {
                    await session.FollowUpAsync(text).ConfigureAwait(false);
                    return;
                }
                await session.PromptAsync(text, source: "interactive").ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                events.Enqueue(new JsonObject { ["type"] = "ui_error", ["message"] = ex.Message });
            }
        }

        async Task RunBashAsync(string command, bool exclude)
        {
            var comp = new BashExecutionComponent(command, tui, exclude);
            activeBash[Guid.NewGuid().ToString()] = comp;
            bashDefault.Add(comp);
            PostToUi(() => AddComponent(comp));
            try
            {
                var data = await session.ExecuteBashAsync(command, exclude, null).ConfigureAwait(false);
                var exitCode = data["exit_code"] is JsonValue ev && ev.TryGetValue<int>(out var ec) ? ec : (int?)null;
                var cancelled = PiJson.Bool(data, "cancelled") == true || PiJson.Bool(data, "aborted") == true;
                var truncated = PiJson.Bool(data, "truncated") == true;
                comp.SetComplete(exitCode, cancelled, PiJson.Str(data, "full_output_path"), PiJson.Str(data, "full_output_error"), truncated);
                PostToUi(() => dirty = true);
            }
            catch (Exception ex)
            {
                comp.AppendOutput(ex.Message + "\n");
                comp.SetComplete(1, false);
                PostToUi(() => { dirty = true; });
            }
        }

        void ShowSelector(string title, IEnumerable<string> choices, Action<string?> onPick)
        {
            var items = choices.Select(c => new SelectItem { Value = c, Label = c }).ToList();
            if (items.Count == 0) { onPick(null); return; }
            dirty = true;
            void Show()
            {
                var list = new SelectList(items, Math.Min(12, Math.Max(3, items.Count)), InteractiveTheme.GetSelectListTheme());
                var container = new Container();
                container.AddChild(new Text(title, 1, 0));
                container.AddChild(new DynamicBorder());
                container.AddChild(list);
                container.AddChild(new DynamicBorder());
                var handle = tui.ShowOverlay(container, new OverlayOptions { Anchor = "center", Width = Math.Min(74, Math.Max(32, tui.Terminal.Columns - 4)), MarginAll = 1 });
                void Close(string? value) { handle.Hide(); tui.SetFocus(editor); onPick(value); dirty = true; }
                list.OnSelect = item => Close(item.Value);
                list.OnCancel = () => Close(null);
            }
            PostToUi(Show);
        }

        void ShowInputDialog(string title, string? placeholder, Action<string?> onDone)
        {
            void Show()
            {
                var input = new Input("> ", placeholder ?? "");
                input.Focused = true;
                var container = new Container();
                container.AddChild(new Text(title, 1, 0));
                container.AddChild(new DynamicBorder());
                container.AddChild(input);
                container.AddChild(new DynamicBorder());
                var handle = tui.ShowOverlay(container, new OverlayOptions { Anchor = "center", Width = Math.Min(74, Math.Max(32, tui.Terminal.Columns - 4)), MarginAll = 1 });
                void Close(string? value) { input.OnSubmit = null; input.OnEscape = null; handle.Hide(); tui.SetFocus(editor); onDone(value); dirty = true; }
                input.OnSubmit = v => Close(v);
                input.OnEscape = () => Close(null);
            }
            PostToUi(Show);
        }

        async Task HandleSlashCommandAsync(string input)
        {
            var space = input.IndexOf(' ');
            var name = space == -1 ? input[1..] : input[1..space];
            var argText = space == -1 ? "" : input[(space + 1)..].Trim();
            // Extension command takes precedence via AgentSession prompt path.
            if (session.Extensions?.Commands.Any(c => c.Name == name) == true)
            {
                _ = RunPromptAsync(input);
                return;
            }
            switch (name)
            {
                case "quit":
                case "exit":
                    RequestExit(0);
                    return;
                case "help":
                case "hotkeys":
                    AddNotice("Commands: /model [provider/model] · /thinking <level> · /settings · /new · /name <name> · /session · /compact · /copy · /export · /reload · /mcp · /hotkeys · /help · /quit");
                    AddNotice($"Keys: Enter submit · Ctrl+C clear · Ctrl+D exit · Ctrl+O expand tools · Shift+Tab thinking · Ctrl+P model · Esc abort");
                    return;
                case "model":
                {
                    if (argText.Length > 0)
                    {
                        var slash = argText.IndexOf('/');
                        var model = slash > 0 ? session.ModelRuntime.GetModel(argText[..slash], argText[(slash + 1)..]) : session.ModelRuntime.GetAvailable().FirstOrDefault(m => m.Id == argText);
                        if (model is null) { AddError($"Model not found: {argText}"); return; }
                        session.SetModel(model);
                        AddNotice($"Model set to {model.Provider}/{model.Id}");
                        return;
                    }
                    var models = session.ModelRuntime.GetAvailable().Select(m => $"{m.Provider}/{m.Id}").ToList();
                    ShowSelector("Select model", models, picked =>
                    {
                        if (picked is null) return;
                        var s = picked.IndexOf('/');
                        var m = session.ModelRuntime.GetModel(picked[..s], picked[(s + 1)..]);
                        if (m is not null)
                        {
                            session.SetModel(m);
                            PostToUi(() => AddNotice($"Model set to {m.Provider}/{m.Id}"));
                        }
                    });
                    return;
                }
                case "thinking":
                {
                    if (argText.Length == 0)
                    {
                        ShowSelector($"Thinking level (current: {session.ThinkingLevel})", ArgsParser.ThinkingLevels, picked =>
                        {
                            if (picked is null) return;
                            session.SetThinkingLevel(picked);
                            PostToUi(() => AddNotice($"Thinking level set to {picked}"));
                        });
                        return;
                    }
                    if (!ArgsParser.IsValidThinkingLevel(argText)) { AddError($"Invalid thinking level \"{argText}\". Valid values: {string.Join(", ", ArgsParser.ThinkingLevels)}"); return; }
                    session.SetThinkingLevel(argText);
                    AddNotice($"Thinking level set to {argText}");
                    return;
                }
                case "settings":
                {
                    var items = new List<SettingItem>
                    {
                        new() { Id = "autoCompact", Label = "Auto-compact", CurrentValue = session.AutoCompactionEnabled ? "on" : "off", Values = new[] { "off", "on" } },
                        new() { Id = "thinking", Label = "Thinking level", CurrentValue = session.ThinkingLevel, Values = ArgsParser.ThinkingLevels },
                        new() { Id = "theme", Label = "Theme", CurrentValue = ThemeLibrary.CurrentThemeName ?? "dark", Values = ThemeLibrary.GetAvailableThemes().ToArray() },
                    };
                    PostToUi(() =>
                    {
                        OverlayHandle? handle = null;
                        var list = new SettingsList(items, 8, InteractiveTheme.GetSettingsListTheme(), (id, value) =>
                        {
                            if (id == "autoCompact") session.AutoCompactionEnabled = value == "on";
                            else if (id == "thinking") session.SetThinkingLevel(value);
                            else if (id == "theme") ThemeLibrary.SetTheme(value, false);
                            dirty = true;
                        }, () => { handle?.Hide(); tui.SetFocus(editor); dirty = true; }, false);
                        var container = new Container();
                        container.AddChild(new Text("Settings", 1, 0));
                        container.AddChild(new DynamicBorder());
                        container.AddChild(list);
                        container.AddChild(new DynamicBorder());
                        handle = tui.ShowOverlay(container, new OverlayOptions { Anchor = "center", Width = Math.Min(74, Math.Max(32, tui.Terminal.Columns - 4)), MarginAll = 1 });
                    });
                    return;
                }
                case "new":
                {
                    var newMgr = args.NoSession ? SessionManager.InMemory(session.Cwd) : SessionManager.Create(session.Cwd, args.SessionDir);
                    var newSession = new AgentSession(new AgentSessionOptions
                    {
                        Cwd = session.Cwd, AgentDir = session.AgentDir, ModelRuntime = session.ModelRuntime, SessionManager = newMgr,
                        ResourceLoader = session.ResourceLoader, Model = session.Model, ThinkingLevel = session.ThinkingLevel,
                        Tools = session.Tools, Settings = session.Settings, AutoCompactionEnabled = session.AutoCompactionEnabled,
                        AutoRetryEnabled = session.AutoRetryEnabled, SteeringMode = session.SteeringMode, FollowUpMode = session.FollowUpMode,
                    });
                    if (session.Extensions is not null) { newSession.Extensions = session.Extensions; session.Extensions.AttachSession(newSession, extensionUi, "tui", true); }
                    unsubscribe?.Invoke();
                    session = newSession;
                    AttachSessionEvents();
                    transcript.Clear();
                    var modelText = session.Model is not null ? $"{session.Model.Provider}/{session.Model.Id}" : "no-model";
                    AddComponent(new Text(InteractiveTheme.T.Fg("dim", $"New session · {session.SessionManager.SessionId} · {modelText}"), 1, 0));
                    return;
                }
                case "name":
                {
                    if (argText.Length == 0) { ShowInputDialog("Session name", "name", value => { if (value is not null) { session.SetSessionName(value); PostToUi(() => AddNotice($"Session named \"{value}\"")); } }); return; }
                    session.SetSessionName(argText);
                    AddNotice($"Session named \"{argText}\"");
                    return;
                }
                case "session":
                {
                    var mgr = session.SessionManager;
                    AddNotice($"Session: {mgr.SessionId}\nCWD: {session.Cwd}\nModel: {(session.Model is not null ? session.Model.Provider + "/" + session.Model.Id : "none")}\nThinking: {session.ThinkingLevel}\nMessages: {session.Messages.Count}\nName: {mgr.GetSessionName() ?? "(unnamed)"}\nFile: {mgr.SessionFile ?? "(in-memory)"}");
                    return;
                }
                case "compact":
                    try { await session.CompactAsync(argText.Length > 0 ? argText : null); AddNotice("Compaction completed."); }
                    catch (Exception ex) { AddError($"Compaction failed: {ex.Message}"); }
                    return;
                case "copy":
                {
                    var text = session.LastAssistantText ?? "";
                    if (text.Length == 0) { AddNotice("No assistant message to copy."); return; }
                    var b64 = Convert.ToBase64String(Encoding.UTF8.GetBytes(text));
                    tui.Terminal.Write($"\x1b]52;c;{b64}\x07");
                    AddNotice("Copied last assistant message.");
                    return;
                }
                case "export":
                {
                    try
                    {
                        var source = session.SessionManager.SessionFile;
                        if (string.IsNullOrEmpty(source)) { AddError("Cannot export: session is not persisted."); return; }
                        var outPath = argText.Length > 0 ? PiPaths.ResolvePath(argText, session.Cwd) : null;
                        var exported = SessionExportHtml.ExportFromFile(source!, outPath, session.Cwd);
                        AddNotice($"Exported to: {exported}");
                    }
                    catch (Exception ex) { AddError($"Export failed: {ex.Message}"); }
                    return;
                }
                case "reload":
                    TuiKeybindings.Set(KeybindingsManager.Create(session.AgentDir));
                    ThemeLibrary.SetTheme(settings.GetTheme() ?? "dark", false);
                    AddNotice("Reloaded keybindings and theme.");
                    return;
                case "mcp":
                {
                    try
                    {
                        var config = McpConfig.Load(session.AgentDir, session.Cwd, true);
                        if (config.Servers.Count == 0) AddNotice("No MCP servers configured.");
                        else AddNotice(string.Join("\n", config.Servers.Select(s => $"{s.Name}: {(PiJson.Bool(s.Config, "enabled") == false ? "disabled" : "configured")} ({(s.Config.ContainsKey("url") ? "http" : "stdio")})")));
                    }
                    catch (Exception ex) { AddError($"MCP: {ex.Message}"); }
                    return;
                }
                case "resume":
                case "fork":
                case "clone":
                case "tree":
                case "import":
                case "share":
                case "bug":
                case "changelog":
                case "trust":
                case "login":
                case "logout":
                case "scoped-models":
                    AddNotice($"/{name} is available in the full workflow; current session: {session.SessionManager.SessionId}");
                    return;
                default:
                    AddError($"Unknown command: /{name}");
                    return;
            }
        }

        void HandleEditorSubmit(string text)
        {
            var trimmed = text.Trim();
            if (trimmed.Length == 0) return;
            if (trimmed.StartsWith("/", StringComparison.Ordinal))
            {
                _ = Task.Run(async () =>
                {
                    try { await HandleSlashCommandAsync(trimmed).ConfigureAwait(false); }
                    catch (Exception ex) { PostToUi(() => AddError(ex.Message)); }
                    PostToUi(() => dirty = true);
                });
                return;
            }
            if (trimmed.StartsWith("!!", StringComparison.Ordinal) || trimmed.StartsWith("!", StringComparison.Ordinal))
            {
                var exclude = trimmed.StartsWith("!!", StringComparison.Ordinal);
                var command = exclude ? trimmed[2..].Trim() : trimmed[1..].Trim();
                if (command.Length > 0) _ = Task.Run(() => RunBashAsync(command, exclude));
                return;
            }
            PostToUi(() => AddComponent(new UserMessageComponent(trimmed)));
            _ = Task.Run(() => RunPromptAsync(trimmed));
        }

        editor.OnSubmit = HandleEditorSubmit;

        tui.AddInputListener(data =>
        {
            if (extensionUi.HandleTerminalInput(data))
                return new TuiInputListenerResult { Consume = true };
            var isOverlay = tui.HasOverlay();
            if (!isOverlay && data == "\x1b" && session.IsStreaming)
            {
                _ = session.AbortAsync();
                return new TuiInputListenerResult { Consume = true };
            }
            if (!isOverlay && TuiKeybindings.Matches(data, "app.clear"))
            {
                if (editor.GetText().Length > 0) { editor.SetText(""); dirty = true; }
                else RequestExit(0);
                return new TuiInputListenerResult { Consume = true };
            }
            if (!isOverlay && TuiKeybindings.Matches(data, "app.exit"))
            {
                if (editor.GetText().Length == 0) RequestExit(0);
                else return null;
                return new TuiInputListenerResult { Consume = true };
            }
            if (!isOverlay && TuiKeybindings.Matches(data, "app.thinking.cycle"))
            {
                var levels = ArgsParser.ThinkingLevels;
                var idx = Array.IndexOf(levels, session.ThinkingLevel);
                session.SetThinkingLevel(levels[(idx + 1) % levels.Length]);
                dirty = true;
                return new TuiInputListenerResult { Consume = true };
            }
            if (!isOverlay && TuiKeybindings.Matches(data, "app.model.cycleForward"))
            {
                var models = session.ModelRuntime.GetAvailable().ToList();
                if (models.Count > 0)
                {
                    var idx = models.FindIndex(m => session.Model is not null && m.Provider == session.Model.Provider && m.Id == session.Model.Id);
                    session.SetModel(models[(idx + 1) % models.Count]);
                    dirty = true;
                }
                return new TuiInputListenerResult { Consume = true };
            }
            if (!isOverlay && TuiKeybindings.Matches(data, "app.model.select"))
            {
                var models = session.ModelRuntime.GetAvailable().Select(m => $"{m.Provider}/{m.Id}").ToList();
                ShowSelector("Select model", models, picked =>
                {
                    if (picked is null) return;
                    var s = picked.IndexOf('/');
                    var m = session.ModelRuntime.GetModel(picked[..s], picked[(s + 1)..]);
                    if (m is not null) { session.SetModel(m); PostToUi(() => AddNotice($"Model set to {m.Provider}/{m.Id}")); }
                });
                return new TuiInputListenerResult { Consume = true };
            }
            if (!isOverlay && TuiKeybindings.Matches(data, "app.tools.expand"))
            {
                toolsExpanded = !toolsExpanded;
                foreach (var row in activeTools.Values) row.SetExpanded(toolsExpanded);
                dirty = true;
                return new TuiInputListenerResult { Consume = true };
            }
            if (!isOverlay && TuiKeybindings.Matches(data, "app.thinking.toggle"))
            {
                hideThinking = !hideThinking;
                foreach (var comp in activeAssistant.Values) comp.SetHideThinkingBlock(hideThinking);
                dirty = true;
                return new TuiInputListenerResult { Consume = true };
            }
            return null;
        });

        tui.Start();
        tui.RenderNow(true);

        if (!string.IsNullOrEmpty(initialMessage))
            _ = Task.Run(() => RunPromptAsync(initialMessage!));
        if (remainingMessages is { Count: > 0 })
            _ = Task.Run(async () => { foreach (var m in remainingMessages) await RunPromptAsync(m).ConfigureAwait(false); });

        try
        {
            while (!exitRequested)
            {
                var processed = false;
                while (pendingUiActions.TryDequeue(out var action))
                {
                    try { action(); } catch (Exception ex) { AddError(ex.Message); }
                    processed = true; dirty = true;
                }
                while (terminal.Input.TryDequeue(out var input))
                {
                    var chunks = SplitInput(input);
                    foreach (var chunk in chunks)
                    {
                        try { tui.InjectInput(chunk); } catch (Exception ex) { AddError(ex.Message); }
                        dirty = true;
                        if (exitRequested) break;
                        if (tui.HasOverlay() && chunk is "\r" or "\n" or "\x1b" or "\x03") { }
                    }
                    processed = true;
                    if (exitRequested) break;
                }
                while (events.TryDequeue(out var ev))
                {
                    if (PiJson.Str(ev, "type") == "ui_error")
                    {
                        // Error thrown while prompting
                        var msg = PiJson.Str(ev, "message") ?? "Error";
                        AddError(msg);
                    }
                    else ProcessSessionEvent(ev);
                    processed = true;
                    dirty = true;
                }
                while (terminal.Resizes.TryDequeue(out _)) dirty = true;
                if (dirty && !exitRequested)
                {
                    try { tui.RenderNow(); } catch (Exception ex) { AddError(ex.Message); }
                    dirty = false;
                }
                if (!processed) await Task.Delay(16).ConfigureAwait(false);
                else await Task.Delay(1).ConfigureAwait(false);
            }
        }
        finally
        {
            try { if (session.IsStreaming) await session.AbortAsync().ConfigureAwait(false); } catch { }
            unsubscribe?.Invoke();
            tui.Stop();
        }
        return exitCode;
    }

    private static IEnumerable<string> SplitInput(string data)
    {
        var i = 0;
        while (i < data.Length)
        {
            if (data[i] == '\x1b')
            {
                if (i + 1 < data.Length && data[i + 1] == '[')
                {
                    if (i + 6 < data.Length && data.AsSpan(i).StartsWith("\x1b[200~"))
                    {
                        var end = data.IndexOf("\x1b[201~", i + 6, StringComparison.Ordinal);
                        var stop = end < 0 ? data.Length : end + 6;
                        yield return data[i..stop];
                        i = stop;
                        continue;
                    }
                    var j = i + 2;
                    while (j < data.Length && (data[j] < '@' || data[j] > '~')) j++;
                    var len = Math.Min(data.Length, j + 1) - i;
                    yield return data.Substring(i, len);
                    i += len;
                    continue;
                }
                if (i + 1 < data.Length && data[i + 1] == 'O')
                {
                    var len = Math.Min(data.Length, i + 3) - i;
                    yield return data.Substring(i, len);
                    i += len;
                    continue;
                }
                if (i + 1 < data.Length && data[i + 1] == ']')
                {
                    var j = i + 2;
                    while (j < data.Length && data[j] != '\x07' && !(data[j] == '\x1b' && j + 1 < data.Length && data[j + 1] == '\\')) j++;
                    var len = j < data.Length ? (data[j] == '\x07' ? j + 1 : Math.Min(data.Length, j + 2)) : data.Length;
                    len -= i;
                    yield return data.Substring(i, len);
                    i += len;
                    continue;
                }
                if (i + 1 < data.Length)
                {
                    yield return data.Substring(i, 2);
                    i += 2;
                    continue;
                }
                yield return "\x1b";
                i++;
                continue;
            }
            if (char.IsHighSurrogate(data[i]) && i + 1 < data.Length && char.IsLowSurrogate(data[i + 1]))
            {
                yield return data.Substring(i, 2);
                i += 2;
                continue;
            }
            yield return data[i].ToString();
            i++;
        }
    }

    private static FooterStats BuildFooterStats(AgentSession session)
    {
        double input = 0, output = 0, cacheRead = 0, cacheWrite = 0, cost = 0;
        double? latestCacheHit = null;
        foreach (var entry in session.SessionManager.Entries)
        {
            var type = PiJson.Str(entry, "type");
            JsonObject? usage = null;
            if (type == "usage") usage = entry["usage"] as JsonObject;
            else if (type == "message" && entry["message"] is JsonObject m && PiJson.Str(m, "role") == "assistant") usage = m["usage"] as JsonObject;
            else if ((type == "branch_summary" || type == "compaction") && entry["usage"] is JsonObject u) usage = u;
            if (usage is null) continue;
            var i = PiJson.Double(usage, "input") ?? 0;
            var o = PiJson.Double(usage, "output") ?? 0;
            var cr = PiJson.Double(usage, "cacheRead") ?? 0;
            var cw = PiJson.Double(usage, "cacheWrite") ?? 0;
            var ct = PiJson.Double(usage["cost"] as JsonObject, "total") ?? 0;
            input += i; output += o; cacheRead += cr; cacheWrite += cw; cost += ct;
            if (type == "message" && entry["message"] is JsonObject am && PiJson.Str(am, "role") == "assistant")
            {
                var prompt = i + cr + cw;
                latestCacheHit = prompt > 0 ? cr / prompt * 100 : null;
            }
        }
        var contextUsage = session.GetContextUsage();
        var contextWindow = contextUsage is not null ? (int?)(PiJson.Long(contextUsage, "contextWindow") ?? 0) : session.Model?.ContextWindow ?? 0;
        double? percent = contextUsage is not null && contextUsage["percent"] is JsonValue pv && pv.TryGetValue<double>(out var pct) ? pct : null;
        var model = session.Model;
        return new FooterStats
        {
            ModelId = model?.Id ?? "no-model",
            ModelReasoning = model?.Reasoning ?? false,
            ThinkingLevel = session.ThinkingLevel,
            Cwd = session.Cwd,
            Home = Environment.GetEnvironmentVariable("HOME"),
            Branch = null,
            SessionName = session.SessionManager.GetSessionName(),
            Input = input, Output = output, CacheRead = cacheRead, CacheWrite = cacheWrite, Cost = cost,
            LatestCacheHitRate = latestCacheHit,
            ContextWindow = (double)contextWindow,
            ContextPercent = percent,
            ContextPercentValue = (double)(percent ?? 0),
            AutoCompactEnabled = session.AutoCompactionEnabled,
            AvailableProviderCount = session.ModelRuntime.GetAvailable().Select(m => m.Provider).Distinct().Count(),
            Provider = model?.Provider,
            ExtensionStatuses = null,
        };
    }
}
