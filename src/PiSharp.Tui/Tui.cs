using System.Text;
using System.Text.RegularExpressions;
using PiSharp.Core.Terminal;

namespace PiSharp.Tui;

public sealed class TuiMouseEvent
{
    public string Type { get; set; } = "press";
    public string Button { get; set; } = "left";
    public int X { get; set; }
    public int Y { get; set; }
    public int ScreenX { get; set; }
    public int ScreenY { get; set; }
    public int Width { get; set; }
    public int Height { get; set; }
    public bool Shift { get; set; }
    public bool Alt { get; set; }
    public bool Ctrl { get; set; }
    public int? WheelDelta { get; set; }
    public int? ClickCount { get; set; }
}

public sealed class TuiMouseEventResult
{
    public bool? Handled { get; set; }
    public bool? Capture { get; set; }
    public bool? Focus { get; set; }
    public bool? Render { get; set; }
}

public sealed class TuiInputListenerResult
{
    public bool Consume { get; set; }
    public string? Data { get; set; }
}

public sealed class OverlayOptions
{
    public string Anchor { get; set; } = "center";
    public int? Width { get; set; }
    public int? MaxHeight { get; set; }
    public int? MinWidth { get; set; }
    public int? Row { get; set; }
    public int? Col { get; set; }
    public int? OffsetX { get; set; }
    public int? OffsetY { get; set; }
    public int MarginTop { get; set; }
    public int MarginRight { get; set; }
    public int MarginBottom { get; set; }
    public int MarginLeft { get; set; }
    public int MarginAll { get; set; }
    public bool NonCapturing { get; set; }
    public Func<int, int, bool>? Visible { get; set; }
    public int MarginTopResolved => MarginAll != 0 ? MarginAll : MarginTop;
    public int MarginRightResolved => MarginAll != 0 ? MarginAll : MarginRight;
    public int MarginBottomResolved => MarginAll != 0 ? MarginAll : MarginBottom;
    public int MarginLeftResolved => MarginAll != 0 ? MarginAll : MarginLeft;
}

public sealed class OverlayBounds
{
    public int Row { get; init; }
    public int Col { get; init; }
    public int Width { get; init; }
    public int Height { get; init; }
}

public sealed class OverlayHandle
{
    internal IComponent Component { get; }
    internal OverlayOptions? Options { get; }
    internal OverlayEntry Entry { get; }
    internal OverlayHandle(IComponent component, OverlayOptions? options, OverlayEntry entry) { Component = component; Options = options; Entry = entry; }
    public Action? HideAction { get; init; }
    public Action<bool>? SetHiddenAction { get; init; }
    public Func<bool>? IsHiddenFunc { get; init; }
    public Action? FocusAction { get; init; }
    public Action<IComponent?>? UnfocusAction { get; init; }
    public Func<bool>? IsFocusedFunc { get; init; }
    public Func<OverlayBounds?>? GetBoundsFunc { get; init; }
    public void Hide() => HideAction?.Invoke();
    public void SetHidden(bool hidden) => SetHiddenAction?.Invoke(hidden);
    public bool IsHidden() => IsHiddenFunc?.Invoke() ?? false;
    public void Focus() => FocusAction?.Invoke();
    public void Unfocus(IComponent? target = null) => UnfocusAction?.Invoke(target);
    public bool IsFocused() => IsFocusedFunc?.Invoke() ?? false;
    public OverlayBounds? GetBounds() => GetBoundsFunc?.Invoke();
}

public sealed class OverlayEntry
{
    public required IComponent Component { get; init; }
    public OverlayOptions? Options { get; init; }
    public IComponent? PreFocus { get; set; }
    public bool Hidden { get; set; }
    public int FocusOrder { get; set; }
    public OverlayBounds? Bounds { get; set; }
}

public sealed class TuiStopOptions { public bool PreserveScreen { get; set; } }

public interface ITui : IComponent
{
    string Mode { get; }
    List<IComponent> Children { get; }
    ITerminal Terminal { get; }
    int FullRedraws { get; }
    void AddChild(IComponent component);
    void RemoveChild(IComponent component);
    void Clear();
    bool GetShowHardwareCursor();
    void SetShowHardwareCursor(bool enabled);
    bool GetClearOnShrink();
    void SetClearOnShrink(bool enabled);
    void SetFocus(IComponent? component);
    IComponent? GetFocusedComponent();
    OverlayHandle ShowOverlay(IComponent component, OverlayOptions? options = null);
    void HideOverlay();
    bool HasOverlay();
    void Start();
    void Stop(TuiStopOptions? options = null);
    void RenderNow(bool force = false);
    void InjectInput(string data);
    void RequestRender(bool force = false);
    Action AddInputListener(Func<string, TuiInputListenerResult?> listener);
    void RemoveInputListener(Func<string, TuiInputListenerResult?> listener);
}

public interface IViewportTui : ITui
{
    void SetLayoutRoot(IComponent? component);
}

public abstract class TuiBase : Container, ITui
{
    public abstract string Mode { get; }
    public ITerminal Terminal { get; }
    public int FullRedraws => _fullRedrawCount;
    protected int _fullRedrawCount;
    private IComponent? _focusedComponent;
    private readonly List<Func<string, TuiInputListenerResult?>> _inputListeners = new();
    private readonly List<OverlayEntry> _overlayStack = new();
    protected bool HasOverlayEntries => _overlayStack.Count > 0;
    private readonly List<(OverlayEntry Entry, List<string> Lines, int Row, int Col, int Width)> _renderedOverlayLayouts = new();
    private int _focusOrderCounter;
    private bool _showHardwareCursor;
    private bool _clearOnShrink;
    protected bool Stopped;
    protected bool ContentChanged = true;

    public TuiBase(ITerminal terminal, bool showHardwareCursor = false)
    {
        Terminal = terminal;
        _showHardwareCursor = showHardwareCursor;
    }

    protected abstract void DoRender();
    protected virtual void ResetRenderState() { }
    protected virtual void BeforeTerminalStart() { }
    protected virtual void AfterTerminalStart() { }
    protected virtual void BeforeTerminalStop(TuiStopOptions options) { }
    protected virtual void AfterTerminalStop(TuiStopOptions options) { }

    public bool GetShowHardwareCursor() => _showHardwareCursor;
    public virtual void SetShowHardwareCursor(bool enabled)
    {
        if (_showHardwareCursor == enabled) return;
        _showHardwareCursor = enabled;
        if (!enabled) HideTerminalCursor();
        RequestRender();
    }
    public bool GetClearOnShrink() => _clearOnShrink;
    public void SetClearOnShrink(bool enabled) => _clearOnShrink = enabled;
    public IComponent? GetFocusedComponent() => _focusedComponent;

    public void SetFocus(IComponent? component) => SetFocusInternal(component, "clear");

    private void SetFocusInternal(IComponent? component, string overlayFocusRestore)
    {
        ContentChanged = true;
        if (_focusedComponent is IFocusable pf) pf.Focused = false;
        _focusedComponent = component;
        if (component is IFocusable nf) nf.Focused = true;
    }

    public OverlayHandle ShowOverlay(IComponent component, OverlayOptions? options = null)
    {
        var entry = new OverlayEntry
        {
            Component = component, Options = options, PreFocus = _focusedComponent, Hidden = false,
            FocusOrder = ++_focusOrderCounter,
        };
        _overlayStack.Add(entry);
        if (!(options?.NonCapturing ?? false) && IsOverlayVisible(entry)) SetFocusInternal(component, "clear");
        HideTerminalCursor();
        RequestRender();
        return new OverlayHandle(component, options, entry)
        {
            HideAction = () =>
            {
                var index = _overlayStack.IndexOf(entry);
                if (index == -1) return;
                _overlayStack.RemoveAt(index);
                foreach (var overlay in _overlayStack) if (ReferenceEquals(overlay.PreFocus, component)) overlay.PreFocus = entry.PreFocus;
                if (ReferenceEquals(_focusedComponent, component))
                {
                    var topVisible = GetTopmostVisibleOverlay();
                    SetFocusInternal(topVisible?.Component ?? entry.PreFocus, "clear");
                }
                if (_overlayStack.Count == 0) HideTerminalCursor();
                RequestRender();
            },
            SetHiddenAction = hidden =>
            {
                if (entry.Hidden == hidden) return;
                entry.Hidden = hidden;
                if (hidden)
                {
                    if (ReferenceEquals(_focusedComponent, component))
                    {
                        var topVisible = GetTopmostVisibleOverlay();
                        SetFocusInternal(topVisible?.Component ?? entry.PreFocus, "clear");
                    }
                }
                else if (!(options?.NonCapturing ?? false) && IsOverlayVisible(entry))
                {
                    entry.FocusOrder = ++_focusOrderCounter;
                    SetFocusInternal(component, "clear");
                }
                RequestRender();
            },
            IsHiddenFunc = () => entry.Hidden,
            FocusAction = () => { if (!_overlayStack.Contains(entry) || !IsOverlayVisible(entry)) return; entry.FocusOrder = ++_focusOrderCounter; SetFocusInternal(component, "clear"); RequestRender(); },
            UnfocusAction = target =>
            {
                if (!ReferenceEquals(_focusedComponent, component) && target is null) return;
                var topVisible = GetTopmostVisibleOverlay();
                var fallback = topVisible is not null && !ReferenceEquals(topVisible, entry) ? topVisible.Component : entry.PreFocus;
                SetFocusInternal(target ?? fallback, "clear");
                RequestRender();
            },
            IsFocusedFunc = () => ReferenceEquals(_focusedComponent, component),
            GetBoundsFunc = () => _overlayStack.Contains(entry) && IsOverlayVisible(entry) && entry.Bounds is not null ? entry.Bounds : null,
        };
    }

    public void HideOverlay()
    {
        if (_overlayStack.Count == 0) return;
        var overlay = _overlayStack[^1];
        foreach (var o in _overlayStack) if (!ReferenceEquals(o, overlay) && ReferenceEquals(o.PreFocus, overlay.Component)) o.PreFocus = overlay.PreFocus;
        _overlayStack.RemoveAt(_overlayStack.Count - 1);
        if (ReferenceEquals(_focusedComponent, overlay.Component))
        {
            var topVisible = GetTopmostVisibleOverlay();
            SetFocusInternal(topVisible?.Component ?? overlay.PreFocus, "clear");
        }
        if (_overlayStack.Count == 0) HideTerminalCursor();
        RequestRender();
    }

    public bool HasOverlay() => _overlayStack.Any(IsOverlayVisible);
    protected bool IsOverlayFocused() => _overlayStack.Any(e => ReferenceEquals(e.Component, _focusedComponent) && IsOverlayVisible(e));
    private void HideTerminalCursor() { if (!Stopped) Terminal.HideCursor(); }
    private bool IsOverlayVisible(OverlayEntry entry)
    {
        if (entry.Hidden) return false;
        if (entry.Options?.Visible is not null) return entry.Options.Visible(Terminal.Columns, Terminal.Rows);
        return true;
    }
    private OverlayEntry? GetTopmostVisibleOverlay()
    {
        OverlayEntry? top = null;
        foreach (var overlay in _overlayStack)
        {
            if ((overlay.Options?.NonCapturing ?? false) || !IsOverlayVisible(overlay)) continue;
            if (top is null || overlay.FocusOrder > top.FocusOrder) top = overlay;
        }
        return top;
    }

    public override void Invalidate()
    {
        foreach (var root in Children) root.Invalidate();
        foreach (var overlay in _overlayStack) overlay.Component.Invalidate();
    }

    public void Start()
    {
        Stopped = false;
        BeforeTerminalStart();
        Terminal.Start(HandleTerminalInput, () => RequestRender());
        AfterTerminalStart();
        Terminal.HideCursor();
        ContentChanged = true;
    }

    public void Stop(TuiStopOptions? options = null)
    {
        options ??= new TuiStopOptions();
        Stopped = true;
        BeforeTerminalStop(options);
        Terminal.ShowCursor();
        Terminal.Stop();
        AfterTerminalStop(options);
    }

    public Action AddInputListener(Func<string, TuiInputListenerResult?> listener)
    {
        _inputListeners.Add(listener);
        return () => _inputListeners.Remove(listener);
    }
    public void RemoveInputListener(Func<string, TuiInputListenerResult?> listener) => _inputListeners.Remove(listener);

    private void HandleTerminalInput(string data)
    {
        if (_inputListeners.Count > 0)
        {
            var current = data;
            foreach (var listener in _inputListeners.ToList())
            {
                var result = listener(current);
                if (result?.Consume == true) return;
                if (result?.Data is not null) current = result.Data;
            }
            if (current.Length == 0) return;
            data = current;
        }
        var focusedOverlay = _overlayStack.FirstOrDefault(o => ReferenceEquals(o.Component, _focusedComponent));
        if (focusedOverlay is not null && !IsOverlayVisible(focusedOverlay))
        {
            var top = GetTopmostVisibleOverlay();
            SetFocusInternal(top?.Component ?? focusedOverlay.PreFocus, "preserve");
        }
        if (_focusedComponent is not null)
        {
            if (TuiKeyParser.IsKeyRelease(data) && !_focusedComponent.WantsKeyRelease) return;
            _focusedComponent.HandleInput(data);
            RequestRender();
        }
    }

    public void InjectInput(string data) => HandleTerminalInput(data);

    public virtual void RenderNow(bool force = false)
    {
        if (force) ResetRenderState();
        ContentChanged = true;
        DoRender();
    }
    public virtual void RequestRender(bool force = false)
    {
        if (force) ResetRenderState();
        ContentChanged = true;
    }

    private int? ParseSize(int? value, int reference) => value;

    private (int Width, int Row, int Col, int? MaxHeight) ResolveOverlayLayout(OverlayOptions? options, int overlayHeight, int termWidth, int termHeight)
    {
        var opt = options ?? new OverlayOptions();
        var marginTop = Math.Max(0, opt.MarginTopResolved);
        var marginRight = Math.Max(0, opt.MarginRightResolved);
        var marginBottom = Math.Max(0, opt.MarginBottomResolved);
        var marginLeft = Math.Max(0, opt.MarginLeftResolved);
        var availWidth = Math.Max(1, termWidth - marginLeft - marginRight);
        var availHeight = Math.Max(1, termHeight - marginTop - marginBottom);
        var width = opt.Width ?? Math.Min(80, availWidth);
        if (opt.MinWidth is int minW) width = Math.Max(width, minW);
        width = Math.Max(1, Math.Min(width, availWidth));
        int? maxHeight = opt.MaxHeight;
        if (maxHeight is int mh) maxHeight = Math.Max(1, Math.Min(mh, availHeight));
        var effectiveHeight = maxHeight is int eh ? Math.Min(overlayHeight, eh) : overlayHeight;
        int row, col;
        if (opt.Row is int r) row = r;
        else row = ResolveAnchorRow(opt.Anchor, effectiveHeight, availHeight, marginTop);
        if (opt.Col is int c) col = c;
        else col = ResolveAnchorCol(opt.Anchor, width, availWidth, marginLeft);
        if (opt.OffsetY is int oy) row += oy;
        if (opt.OffsetX is int ox) col += ox;
        row = Math.Max(marginTop, Math.Min(row, termHeight - marginBottom - effectiveHeight));
        col = Math.Max(marginLeft, Math.Min(col, termWidth - marginRight - width));
        return (width, row, col, maxHeight);
    }
    private static int ResolveAnchorRow(string anchor, int height, int availHeight, int marginTop) => anchor switch
    {
        "top-left" or "top-center" or "top-right" => marginTop,
        "bottom-left" or "bottom-center" or "bottom-right" => marginTop + availHeight - height,
        _ => marginTop + (availHeight - height) / 2,
    };
    private static int ResolveAnchorCol(string anchor, int width, int availWidth, int marginLeft) => anchor switch
    {
        "top-left" or "left-center" or "bottom-left" => marginLeft,
        "top-right" or "right-center" or "bottom-right" => marginLeft + availWidth - width,
        _ => marginLeft + (availWidth - width) / 2,
    };

    protected List<string> CompositeOverlays(List<string> lines, int termWidth, int termHeight)
    {
        _renderedOverlayLayouts.Clear();
        if (_overlayStack.Count == 0) return lines;
        var result = lines.ToList();
        foreach (var entry in _overlayStack) entry.Bounds = null;
        var rendered = new List<(OverlayEntry Entry, List<string> OverlayLines, int Row, int Col, int W)>();
        var minLinesNeeded = result.Count;
        var visible = _overlayStack.Where(IsOverlayVisible).OrderBy(e => e.FocusOrder).ToList();
        foreach (var entry in visible)
        {
            var (width, _, _, maxHeight) = ResolveOverlayLayout(entry.Options, 0, termWidth, termHeight);
            var overlayLines = ResolveFakeCursors(entry.Component.Render(width)).ToList();
            if (maxHeight is int mh && overlayLines.Count > mh) overlayLines = overlayLines.Take(mh).ToList();
            var (w2, row, col, _) = ResolveOverlayLayout(entry.Options, overlayLines.Count, termWidth, termHeight);
            entry.Bounds = new OverlayBounds { Row = row, Col = col, Width = width, Height = overlayLines.Count };
            rendered.Add((entry, overlayLines, row, col, width));
            minLinesNeeded = Math.Max(minLinesNeeded, row + overlayLines.Count);
        }
        _renderedOverlayLayouts.Clear();
        _renderedOverlayLayouts.AddRange(rendered.Select(r => (r.Entry, r.OverlayLines, r.Row, r.Col, r.W)));
        var workingHeight = Math.Max(result.Count, Math.Max(termHeight, minLinesNeeded));
        while (result.Count < workingHeight) result.Add("");
        var viewportStart = Math.Max(0, workingHeight - termHeight);
        foreach (var (entry, overlayLines, row, col, w) in rendered)
        {
            for (var i = 0; i < overlayLines.Count; i++)
            {
                var idx = viewportStart + row + i;
                if (idx < 0 || idx >= result.Count) continue;
                var line = AnsiWidth.VisibleWidth(overlayLines[i]) > w ? AnsiWidth.SliceByColumn(overlayLines[i], 0, w, true) : overlayLines[i];
                result[idx] = AnsiWidth.CompositeTuiLine(result[idx], line, col, w, termWidth);
            }
        }
        return result;
    }

    protected string ResolveFakeCursor(string line)
    {
        if (!line.Contains(AnsiWidth.FakeCursorStart)) return line;
        var resolved = _showHardwareCursor
            ? Regex.Replace(line, @"(\x1b_pi:c\x07)\x1b_pi:fc\x07(.*?)(?:\x1b_pi:/fc\x07|$)", "$1$2", RegexOptions.Singleline)
            : line;
        return resolved.Replace(AnsiWidth.FakeCursorStart, "\x1b[7m").Replace(AnsiWidth.FakeCursorEnd, "\x1b[27m");
    }
    protected List<string> ResolveFakeCursors(IReadOnlyList<string> lines) => lines.Select(ResolveFakeCursor).ToList();

    protected static (int Row, int Col)? ExtractCursorPosition(List<string> lines, int height)
    {
        var viewportTop = Math.Max(0, lines.Count - height);
        for (var row = lines.Count - 1; row >= viewportTop; row--)
        {
            var markerIndex = lines[row].IndexOf(AnsiWidth.CursorMarker, StringComparison.Ordinal);
            if (markerIndex == -1) continue;
            var col = AnsiWidth.VisibleWidth(lines[row][..markerIndex]);
            lines[row] = lines[row].Replace(AnsiWidth.CursorMarker, "");
            return (row, col);
        }
        return null;
    }

    protected string PrepareTextLine(string line)
    {
        var normalized = line.Contains(AnsiWidth.CursorMarker) ? line.Replace(AnsiWidth.CursorMarker, "") : line;
        return AnsiWidth.NormalizeTerminalOutput(normalized);
    }
    protected void ApplyLineResets(List<string> lines)
    {
        for (var i = 0; i < lines.Count; i++)
        {
            if (!AnsiWidth.IsImageLine(lines[i])) lines[i] = PrepareTextLine(lines[i]) + AnsiWidth.SegmentReset;
        }
    }
}

public sealed class TuiMainScreen : TuiBase
{
    public override string Mode => "regular";
    private List<string> _previousLines = new();
    private int _previousWidth;
    private int _previousHeight;
    private int _cursorRow;
    private int _hardwareCursorRow;
    private int _maxLinesRendered;
    private int _previousViewportTop;
    private const string Osc133Prefix = @"^(?:\x1b\]133;[ABC](?:\x07|\x1b\\))+";

    public TuiMainScreen(ITerminal terminal, bool showHardwareCursor = false) : base(terminal, showHardwareCursor) { }

    protected override void ResetRenderState()
    {
        _previousLines = new List<string>();
        _previousWidth = -1; _previousHeight = -1;
        _cursorRow = 0; _hardwareCursorRow = 0; _maxLinesRendered = 0; _previousViewportTop = 0;
    }

    protected override void BeforeTerminalStop(TuiStopOptions options)
    {
        if (options.PreserveScreen || _previousLines.Count == 0) return;
        Terminal.Write(" ");
        var targetRow = _previousLines.Count;
        var lineDiff = targetRow - _hardwareCursorRow;
        if (lineDiff > 0) Terminal.Write($"\x1b[{lineDiff}B");
        else if (lineDiff < 0) Terminal.Write($"\x1b[{-lineDiff}A");
        Terminal.Write("\r\n");
    }

    public override void SetShowHardwareCursor(bool enabled)
    {
        base.SetShowHardwareCursor(enabled);
    }

    protected override void DoRender()
    {
        if (Stopped) return;
        var width = Terminal.Columns;
        var height = Terminal.Rows;
        var widthChanged = _previousWidth != 0 && _previousWidth != width;
        var heightChanged = _previousHeight != 0 && _previousHeight != height;
        var previousBufferLength = _previousHeight > 0 ? _previousViewportTop + _previousHeight : height;
        var prevViewportTop = heightChanged ? Math.Max(0, previousBufferLength - height) : _previousViewportTop;
        var viewportTop = prevViewportTop;
        var hardwareCursorRow = _hardwareCursorRow;
        int ComputeLineDiff(int targetRow) => (targetRow - viewportTop) - (hardwareCursorRow - prevViewportTop);

        var rawLines = Render(width);
        var lines = new List<string>(rawLines.Count);
        for (var i = 0; i < rawLines.Count; i++)
        {
            var raw = rawLines[i];
            lines.Add(ResolveFakeCursor(Regex.Replace(raw, Osc133Prefix, "")));
        }
        if (HasOverlay()) lines = CompositeOverlays(lines, width, height);
        var cursorPos = ExtractCursorPosition(lines, height);
        for (var i = 0; i < lines.Count; i++) lines[i] = PrepareTextLine(lines[i]);

        void FullRender(bool clear)
        {
            _fullRedrawCount++;
            var sb = new StringBuilder();
            sb.Append("\x1b[?2026h");
            if (clear) sb.Append("\x1b[2J\x1b[H\x1b[3J");
            for (var i = 0; i < lines.Count; i++)
            {
                if (i > 0) sb.Append("\r\n");
                var line = lines[i];
                var isImage = AnsiWidth.IsImageLine(line);
                sb.Append(line);
                if (!isImage) sb.Append(AnsiWidth.SegmentReset);
            }
            sb.Append("\x1b[?2026l");
            Terminal.Write(sb.ToString());
            _cursorRow = Math.Max(0, lines.Count - 1);
            _hardwareCursorRow = _cursorRow;
            if (clear) _maxLinesRendered = lines.Count;
            else _maxLinesRendered = Math.Max(_maxLinesRendered, lines.Count);
            var bufferLength = Math.Max(height, lines.Count);
            _previousViewportTop = Math.Max(0, bufferLength - height);
            PositionHardwareCursor(cursorPos, lines.Count);
            _previousLines = lines;
            _previousWidth = width; _previousHeight = height;
        }

        if (_previousLines.Count == 0 && !widthChanged && !heightChanged) { FullRender(false); return; }
        if (widthChanged) { FullRender(true); return; }
        if (heightChanged && Environment.GetEnvironmentVariable("TERMUX_VERSION") is null) { FullRender(true); return; }
        if (GetClearOnShrink() && lines.Count < _maxLinesRendered && !HasOverlayEntries) { FullRender(true); return; }

        var firstChanged = -1; var lastChanged = -1;
        var maxLines = Math.Max(lines.Count, _previousLines.Count);
        for (var i = 0; i < maxLines; i++)
        {
            var oldLine = i < _previousLines.Count ? _previousLines[i] : null;
            var newLine = i < lines.Count ? lines[i] : null;
            if (oldLine != newLine) { if (firstChanged == -1) firstChanged = i; lastChanged = i; }
        }
        var appendedLines = lines.Count > _previousLines.Count;
        var appendStart = appendedLines && firstChanged == _previousLines.Count && firstChanged > 0;

        if (firstChanged == -1)
        {
            PositionHardwareCursor(cursorPos, lines.Count);
            _previousLines = lines; _previousViewportTop = prevViewportTop; _previousHeight = height;
            return;
        }

        if (firstChanged >= lines.Count)
        {
            if (_previousLines.Count > lines.Count)
            {
                var sb = new StringBuilder("\x1b[?2026h");
                var targetRow = Math.Max(0, lines.Count - 1);
                if (targetRow < prevViewportTop) { FullRender(true); return; }
                var lineDiff = ComputeLineDiff(targetRow);
                if (lineDiff > 0) sb.Append($"\x1b[{lineDiff}B");
                else if (lineDiff < 0) sb.Append($"\x1b[{-lineDiff}A");
                sb.Append('\r');
                var extraLines = _previousLines.Count - lines.Count;
                if (extraLines > height) { FullRender(true); return; }
                var clearStartOffset = lines.Count == 0 ? 0 : 1;
                if (extraLines > 0 && clearStartOffset > 0) sb.Append($"\x1b[{clearStartOffset}B");
                for (var i = 0; i < extraLines; i++)
                {
                    sb.Append("\r\x1b[2K");
                    if (i < extraLines - 1) sb.Append("\x1b[1B");
                }
                var moveBack = Math.Max(0, extraLines - 1 + clearStartOffset);
                if (moveBack > 0) sb.Append($"\x1b[{moveBack}A");
                sb.Append("\x1b[?2026l");
                Terminal.Write(sb.ToString());
                _cursorRow = targetRow; _hardwareCursorRow = targetRow;
            }
            PositionHardwareCursor(cursorPos, lines.Count);
            _previousLines = lines; _previousWidth = width; _previousHeight = height; _previousViewportTop = prevViewportTop;
            return;
        }

        if (firstChanged < prevViewportTop) { FullRender(true); return; }

        var outSb = new StringBuilder("\x1b[?2026h");
        var prevViewportBottom = prevViewportTop + height - 1;
        var moveTargetRow = appendStart ? firstChanged - 1 : firstChanged;
        if (moveTargetRow > prevViewportBottom)
        {
            var currentScreenRow = Math.Max(0, Math.Min(height - 1, hardwareCursorRow - prevViewportTop));
            var moveToBottom = height - 1 - currentScreenRow;
            if (moveToBottom > 0) outSb.Append($"\x1b[{moveToBottom}B");
            var scroll = moveTargetRow - prevViewportBottom;
            outSb.Append(string.Concat(Enumerable.Repeat("\r\n", scroll)));
            prevViewportTop += scroll; viewportTop += scroll; hardwareCursorRow = moveTargetRow;
        }
        var ld = ComputeLineDiff(moveTargetRow);
        if (ld > 0) outSb.Append($"\x1b[{ld}B");
        else if (ld < 0) outSb.Append($"\x1b[{-ld}A");
        outSb.Append(appendStart ? "\r\n" : "\r");
        var renderEnd = Math.Min(lastChanged, lines.Count - 1);
        for (var i = firstChanged; i <= renderEnd; i++)
        {
            if (i > firstChanged) outSb.Append("\r\n");
            var line = lines[i];
            outSb.Append("\x1b[2K");
            if (!AnsiWidth.IsImageLine(line) && AnsiWidth.VisibleWidth(line) > width)
            {
                Stop();
                throw new InvalidOperationException($"Rendered line {i} exceeds terminal width ({AnsiWidth.VisibleWidth(line)} > {width}).");
            }
            outSb.Append(line);
            if (!AnsiWidth.IsImageLine(line)) outSb.Append(AnsiWidth.SegmentReset);
        }
        var finalCursorRow = renderEnd;
        if (_previousLines.Count > lines.Count)
        {
            if (renderEnd < lines.Count - 1)
            {
                var moveDown = lines.Count - 1 - renderEnd;
                outSb.Append($"\x1b[{moveDown}B");
                finalCursorRow = lines.Count - 1;
            }
            var extraLines = _previousLines.Count - lines.Count;
            for (var i = lines.Count; i < _previousLines.Count; i++) outSb.Append("\r\n\x1b[2K");
            outSb.Append($"\x1b[{extraLines}A");
        }
        outSb.Append("\x1b[?2026l");
        Terminal.Write(outSb.ToString());
        _cursorRow = Math.Max(0, lines.Count - 1);
        _hardwareCursorRow = finalCursorRow;
        _maxLinesRendered = Math.Max(_maxLinesRendered, lines.Count);
        _previousViewportTop = Math.Max(prevViewportTop, finalCursorRow - height + 1);
        PositionHardwareCursor(cursorPos, lines.Count);
        _previousLines = lines;
        _previousWidth = width; _previousHeight = height;
    }

    private void PositionHardwareCursor((int Row, int Col)? cursorPos, int totalLines)
    {
        if (cursorPos is null || totalLines <= 0) { Terminal.HideCursor(); return; }
        var targetRow = Math.Max(0, Math.Min(cursorPos.Value.Row, totalLines - 1));
        var targetCol = Math.Max(0, cursorPos.Value.Col);
        var rowDelta = targetRow - _hardwareCursorRow;
        var buffer = new StringBuilder();
        if (rowDelta > 0) buffer.Append($"\x1b[{rowDelta}B");
        else if (rowDelta < 0) buffer.Append($"\x1b[{-rowDelta}A");
        buffer.Append($"\x1b[{targetCol + 1}G");
        if (buffer.Length > 0) Terminal.Write(buffer.ToString());
        _hardwareCursorRow = targetRow;
        if (GetShowHardwareCursor()) Terminal.ShowCursor();
        else Terminal.HideCursor();
    }
}

public sealed class TuiAltScreen : TuiBase, IViewportTui
{
    public override string Mode => "fullscreen";
    private List<string> _previousScreen = new();
    private List<string> _lastDocument = new();
    private int _previousScreenWidth;
    private int _previousScreenHeight;
    private IComponent? _layoutRoot;
    private LayoutFrame? _currentLayout;
    private readonly IComponent _implicitDocument;
    private readonly ScrollView _implicitScrollView;
    private bool _altScreenActive;
    private readonly bool _mouseEnabled;
    private bool _copyOnSelect = true;
    private double _wheelScrollLines = 1;

    public int ViewportTop => (_currentLayout?.PrimaryScrollView ?? _implicitScrollView).ScrollTop;
    public bool IsFollowingOutput => (_currentLayout?.PrimaryScrollView ?? _implicitScrollView).IsFollowingEnd;
    public bool GetCopyOnSelect() => _copyOnSelect;
    public void SetCopyOnSelect(bool enabled) => _copyOnSelect = enabled;
    public void SetWheelScrollLines(double lines) => _wheelScrollLines = lines;
    public List<string> GetScreenLines() => _previousScreen.ToList();

    public TuiAltScreen(ITerminal terminal, bool showHardwareCursor = false, int wheelScrollLines = 1, bool mouse = true) : base(terminal, showHardwareCursor)
    {
        _wheelScrollLines = wheelScrollLines; _mouseEnabled = mouse;
        _implicitDocument = new ImplicitDocument(this);
        _implicitScrollView = new ScrollView(_implicitDocument, followEnd: true, primary: true);
        AddInputListener(HandleViewportInput);
    }

    private sealed class ImplicitDocument : ComponentBase
    {
        private readonly TuiAltScreen _owner;
        public ImplicitDocument(TuiAltScreen owner) { _owner = owner; }
        public override IReadOnlyList<string> Render(int width) => _owner.RenderChildren(width);
        public override void Invalidate() { foreach (var c in _owner.Children) c.Invalidate(); }
        public override bool CapturesViewportInput => false;
    }

    internal IReadOnlyList<string> RenderChildren(int width)
    {
        var lines = new List<string>();
        foreach (var child in Children) lines.AddRange(child.Render(width));
        return lines;
    }

    public void SetLayoutRoot(IComponent? component)
    {
        if (ReferenceEquals(_layoutRoot, component)) return;
        _layoutRoot = component; _currentLayout = null; RequestRender();
    }

    public override IReadOnlyList<string> Render(int width) => _layoutRoot?.Render(width) ?? RenderChildren(width);

    protected override void BeforeTerminalStart()
    {
        _altScreenActive = true;
        _lastDocument = new List<string>();
        ResetRenderState();
        var term = (Environment.GetEnvironmentVariable("TERM") ?? "").ToLowerInvariant();
        var multiplexer = Environment.GetEnvironmentVariable("TMUX") is not null || Environment.GetEnvironmentVariable("ZELLIJ") is not null ||
                          Environment.GetEnvironmentVariable("STY") is not null || term.StartsWith("tmux") || term.StartsWith("screen");
        const string enableButtonMotion = "\x1b[?1000h\x1b[?1002h\x1b[?1004h\x1b[?1006h";
        const string enableAllMotion = "\x1b[?1000h\x1b[?1002h\x1b[?1003h\x1b[?1004h\x1b[?1006h";
        var mouseSeq = multiplexer ? enableButtonMotion : enableAllMotion;
        Terminal.Write($"\x1b[?1049h\x1b[?7l{(_mouseEnabled ? mouseSeq : "")}\x1b[2J\x1b[H\x1b[?25l");
    }

    protected override void BeforeTerminalStop(TuiStopOptions options)
    {
        if (!_altScreenActive) return;
        const string disableMouse = "\x1b[?1006l\x1b[?1004l\x1b[?1003l\x1b[?1002l\x1b[?1000l";
        Terminal.Write($"\x1b[?2026h{(_mouseEnabled ? disableMouse : "")}\x1b[?7h\x1b[?2026l");
    }

    protected override void AfterTerminalStop(TuiStopOptions options)
    {
        if (!_altScreenActive) return;
        _altScreenActive = false;
        if (options.PreserveScreen)
        {
            Terminal.Write("\x1b[?2026h\x1b[?1049l\x1b[?25h\x1b[?2026l");
        }
        else
        {
            var width = Math.Max(1, Terminal.Columns);
            var rawDoc = ResolveFakeCursors(Render(width)).Select(RemoveOsc133).ToList();
            var docLines = rawDoc.Select(l => PrepareTextLine(l.Replace(AnsiWidth.CursorMarker, ""))).ToList();
            ApplyLineResets(docLines);
            _lastDocument = docLines.Select(line => AnsiWidth.IsImageLine(line) || AnsiWidth.VisibleWidth(line) <= width ? line : AnsiWidth.SliceByColumn(line, 0, width, true)).ToList();
            var sb = new StringBuilder("\x1b[?2026h\x1b[?1049l\x1b[?7l");
            for (var row = 0; row < _lastDocument.Count; row++)
            {
                if (row > 0) sb.Append("\r\n");
                sb.Append("\r\x1b[2K").Append(_lastDocument[row]);
            }
            sb.Append("\x1b[0m\x1b[?7h\r\n\x1b[?25h\x1b[?2026l");
            Terminal.Write(sb.ToString());
        }
    }

    private static string RemoveOsc133(string line) => Regex.Replace(line, @"^(?:\x1b\]133;[ABC](?:\x07|\x1b\\))+", "");

    protected override void ResetRenderState()
    {
        _previousScreen = new List<string>();
        _previousScreenWidth = 0; _previousScreenHeight = 0; _currentLayout = null;
    }

    public void ScrollBy(int lines)
    {
        (_currentLayout?.PrimaryScrollView ?? _implicitScrollView).ScrollBy(lines);
        RequestRender();
    }
    public void ScrollToTop() { (_currentLayout?.PrimaryScrollView ?? _implicitScrollView).ScrollToStart(); RequestRender(); }
    public void ScrollToBottom() { (_currentLayout?.PrimaryScrollView ?? _implicitScrollView).ScrollToEnd(); RequestRender(); }

    private TuiInputListenerResult? HandleViewportInput(string data)
    {
        if (data == "\x1b[I") return new TuiInputListenerResult { Consume = true };
        if (data == "\x1b[O") return new TuiInputListenerResult { Consume = true };
        var wheel = ParseWheelEvent(data);
        if (wheel is not null)
        {
            var lines = wheel.Value.Direction * (_wheelScrollLines < 0 ? 1 : (int)_wheelScrollLines);
            var primary = _currentLayout?.PrimaryScrollView ?? _implicitScrollView;
            if (_currentLayout is not null)
            {
                foreach (var sv in TuiLayout.GetScrollViewsAt(_currentLayout, wheel.Value.X, wheel.Value.Y))
                {
                    var remaining = sv.ScrollBy(lines);
                    if (remaining == 0 || sv.Overscroll == "contain") { RequestRender(); return new TuiInputListenerResult { Consume = true }; }
                    lines = remaining;
                }
            }
            primary.ScrollBy(lines);
            RequestRender();
            return new TuiInputListenerResult { Consume = true };
        }
        if (Regex.IsMatch(data, @"^\x1b\[<\d+;\d+;\d+[Mm]$")) return new TuiInputListenerResult { Consume = true };
        if (TuiKeybindings.Matches(data, "tui.altScreen.pageUp"))
        {
            var sv = _currentLayout?.PrimaryScrollView ?? _implicitScrollView;
            ScrollBy(-Math.Max(1, sv.ViewportHeight - 4)); return new TuiInputListenerResult { Consume = true };
        }
        if (TuiKeybindings.Matches(data, "tui.altScreen.pageDown"))
        {
            var sv = _currentLayout?.PrimaryScrollView ?? _implicitScrollView;
            ScrollBy(Math.Max(1, sv.ViewportHeight - 4)); return new TuiInputListenerResult { Consume = true };
        }
        if (TuiKeybindings.Matches(data, "tui.altScreen.lineUp")) { ScrollBy(-1); return new TuiInputListenerResult { Consume = true }; }
        if (TuiKeybindings.Matches(data, "tui.altScreen.lineDown")) { ScrollBy(1); return new TuiInputListenerResult { Consume = true }; }
        if (TuiKeybindings.Matches(data, "tui.altScreen.top")) { ScrollToTop(); return new TuiInputListenerResult { Consume = true }; }
        if (TuiKeybindings.Matches(data, "tui.altScreen.bottom")) { ScrollToBottom(); return new TuiInputListenerResult { Consume = true }; }
        return null;
    }

    private static (int Direction, int X, int Y)? ParseWheelEvent(string data)
    {
        var m = Regex.Match(data, @"^\x1b\[<(\d+);(\d+);(\d+)[Mm]$");
        if (m.Success)
        {
            var button = int.Parse(m.Groups[1].Value);
            if ((button & 64) == 0) return null;
            var dir = button & 3;
            if (dir != 0 && dir != 1) return null;
            return (dir == 0 ? -1 : 1, int.Parse(m.Groups[2].Value) - 1, int.Parse(m.Groups[3].Value) - 1);
        }
        if (data.Length == 6 && data.StartsWith("\x1b[M", StringComparison.Ordinal))
        {
            var button = data[3] - 32;
            if ((button & 64) == 0) return null;
            var dir = button & 3;
            if (dir != 0 && dir != 1) return null;
            return (dir == 0 ? -1 : 1, data[4] - 33, data[5] - 33);
        }
        return null;
    }

    protected override void DoRender()
    {
        if (Stopped || !_altScreenActive) return;
        var width = Math.Max(1, Terminal.Columns);
        var height = Math.Max(1, Terminal.Rows);
        var root = _layoutRoot ?? _implicitScrollView;
        var nextLayout = TuiLayout.RenderLayoutFrame(root, width, height, () => RequestRender());
        var screen = ResolveFakeCursors(nextLayout.Lines.Select(RemoveOsc133).ToList());
        screen = CompositeOverlays(screen, width, height);
        if (screen.Count > height) screen = screen.Skip(screen.Count - height).ToList();
        var cursorPos = ExtractCursorPosition(screen, height);
        ApplyLineResets(screen);
        for (var i = 0; i < screen.Count; i++)
        {
            if (!AnsiWidth.IsImageLine(screen[i]) && AnsiWidth.VisibleWidth(screen[i]) > width)
                screen[i] = AnsiWidth.SliceByColumn(screen[i], 0, width, true);
        }
        var fullRedraw = _previousScreen.Count == 0 || _previousScreenWidth != width || _previousScreenHeight != height;
        var buffer = new StringBuilder("\x1b[?2026h");
        if (fullRedraw) { _fullRedrawCount++; buffer.Append("\x1b[2J"); }
        for (var row = 0; row < height; row++)
        {
            if (!fullRedraw && row < _previousScreen.Count && screen[row] == _previousScreen[row]) continue;
            buffer.Append($"\x1b[{row + 1};1H\x1b[2K{screen[row]}");
        }
        if (cursorPos is not null)
        {
            buffer.Append($"\x1b[{cursorPos.Value.Row + 1};{Math.Min(width, cursorPos.Value.Col) + 1}H");
            buffer.Append(GetShowHardwareCursor() ? "\x1b[?25h" : "\x1b[?25l");
        }
        else buffer.Append("\x1b[?25l");
        buffer.Append("\x1b[?2026l");
        Terminal.Write(buffer.ToString());
        _previousScreen = screen;
        _previousScreenWidth = width; _previousScreenHeight = height;
        _currentLayout = nextLayout;
    }
}
