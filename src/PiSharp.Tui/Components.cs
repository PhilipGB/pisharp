using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using PiSharp.Core.Config;
using PiSharp.Core.Terminal;

namespace PiSharp.Tui;

public interface IComponent
{
    IReadOnlyList<string> Render(int width);
    void Invalidate();
    void HandleInput(string data) { }
    void HandleMouse(TuiMouseEvent ev) { }
    bool WantsKeyRelease => false;
    bool CapturesViewportInput => false;
}

public interface IFocusable { bool Focused { get; set; } }

public abstract class ComponentBase : IComponent, IFocusable
{
    public bool Focused { get; set; }
    public virtual void Invalidate() { }
    public abstract IReadOnlyList<string> Render(int width);
    public virtual void HandleInput(string data) { }
    public virtual void HandleMouse(TuiMouseEvent ev) { }
    public virtual bool WantsKeyRelease => false;
    public virtual bool CapturesViewportInput => false;
}

public class Container : ComponentBase
{
    public List<IComponent> Children { get; } = new();
    public virtual void AddChild(IComponent child) { Children.Add(child); }
    public virtual void RemoveChild(IComponent child) { Children.Remove(child); }
    public virtual void Clear() { Children.Clear(); }
    public override void Invalidate() { foreach (var c in Children) c.Invalidate(); }
    public override IReadOnlyList<string> Render(int width)
    {
        var lines = new List<string>();
        foreach (var child in Children) lines.AddRange(child.Render(width));
        return lines;
    }
    public override void HandleInput(string data)
    {
        foreach (var c in Children)
        {
            if (c is IFocusable f && f.Focused) { c.HandleInput(data); return; }
        }
    }
}

public class Text : ComponentBase
{
    private string _text;
    private int _paddingX;
    private readonly int _paddingY;
    private Func<string, string>? _customBgFn;
    public string Value { get => _text; set => SetText(value); }
    public int PaddingX { get => _paddingX; set => _paddingX = value; }
    public int PaddingY => _paddingY;
    public Text(string text = "", int paddingX = 1, int paddingY = 1, Func<string, string>? customBgFn = null)
    { _text = text; _paddingX = paddingX; _paddingY = paddingY; _customBgFn = customBgFn; }
    public void SetText(string text) { if (text == _text) return; _text = text; }
    public void SetCustomBgFn(Func<string, string>? fn) => _customBgFn = fn;
    public void SetPaddingX(int paddingX) => _paddingX = paddingX;
    public override IReadOnlyList<string> Render(int width)
    {
        if (string.IsNullOrEmpty(_text) || string.IsNullOrWhiteSpace(_text)) return Array.Empty<string>();
        var normalized = _text.Replace("\t", "   ");
        var paddingX = Math.Min(_paddingX, Math.Max(0, (width - 1) / 2));
        var contentWidth = Math.Max(1, width - paddingX * 2);
        var wrapped = AnsiWidth.WrapTextWithAnsi(normalized, contentWidth);
        var left = new string(' ', paddingX);
        var content = new List<string>();
        foreach (var line in wrapped)
        {
            var withMargins = left + line + left;
            if (_customBgFn is not null)
            {
                var vis = AnsiWidth.VisibleWidth(withMargins);
                content.Add(_customBgFn(withMargins + new string(' ', Math.Max(0, width - vis))));
            }
            else
            {
                var vis = AnsiWidth.VisibleWidth(withMargins);
                content.Add(withMargins + new string(' ', Math.Max(0, width - vis)));
            }
        }
        var emptyLine = new string(' ', width);
        var result = new List<string>();
        for (var i = 0; i < _paddingY; i++) result.Add(_customBgFn is null ? emptyLine : _customBgFn(emptyLine));
        result.AddRange(content);
        for (var i = 0; i < _paddingY; i++) result.Add(_customBgFn is null ? emptyLine : _customBgFn(emptyLine));
        return result.Count > 0 ? result : new[] { "" };
    }
}

public sealed class TruncatedText : ComponentBase
{
    private readonly string _text;
    private readonly int _paddingX;
    private readonly int _paddingY;
    public TruncatedText(string text, int paddingX = 0, int paddingY = 0) { _text = text; _paddingX = paddingX; _paddingY = paddingY; }
    public override IReadOnlyList<string> Render(int width)
    {
        var result = new List<string>();
        var emptyLine = new string(' ', width);
        for (var i = 0; i < _paddingY; i++) result.Add(emptyLine);
        var availableWidth = Math.Max(1, width - _paddingX * 2);
        var single = _text;
        var nl = _text.IndexOf('\n');
        if (nl >= 0) single = _text[..nl];
        var display = AnsiWidth.TruncateToWidth(single, availableWidth);
        var pad = new string(' ', _paddingX);
        var line = pad + display + pad;
        var padNeeded = Math.Max(0, width - AnsiWidth.VisibleWidth(line));
        result.Add(line + new string(' ', padNeeded));
        for (var i = 0; i < _paddingY; i++) result.Add(emptyLine);
        return result;
    }
}

public sealed class Spacer : ComponentBase
{
    public int Lines { get; set; }
    public Spacer(int lines = 1) { Lines = lines; }
    public void SetLines(int lines) => Lines = lines;
    public override IReadOnlyList<string> Render(int width) => Enumerable.Repeat("", Math.Max(0, Lines)).ToList();
}

public class Box : ComponentBase
{
    public List<IComponent> Children { get; } = new();
    public int PaddingX { get; private set; }
    public int PaddingY { get; private set; }
    public Func<string, string>? BgFn { get; private set; }
    public Box(int paddingX = 1, int paddingY = 1, Func<string, string>? bgFn = null) { PaddingX = paddingX; PaddingY = paddingY; BgFn = bgFn; }
    public void AddChild(IComponent child) => Children.Add(child);
    public void RemoveChild(IComponent child) => Children.Remove(child);
    public void Clear() => Children.Clear();
    public void SetBgFn(Func<string, string>? fn) => BgFn = fn;
    public void SetPaddingX(int px) => PaddingX = px;
    public override void Invalidate() { foreach (var c in Children) c.Invalidate(); }
    public override IReadOnlyList<string> Render(int width)
    {
        if (Children.Count == 0) return Array.Empty<string>();
        var contentWidth = Math.Max(1, width - PaddingX * 2);
        var childLines = new List<string>();
        foreach (var c in Children) childLines.AddRange(c.Render(contentWidth));
        if (childLines.Count == 0) return Array.Empty<string>();
        string ApplyBg(string line)
        {
            var vis = AnsiWidth.VisibleWidth(line);
            var padded = line + new string(' ', Math.Max(0, width - vis));
            return BgFn is not null ? BgFn(padded) : padded;
        }
        var result = new List<string>();
        for (var i = 0; i < PaddingY; i++) result.Add(ApplyBg(""));
        var left = new string(' ', PaddingX);
        foreach (var line in childLines) result.Add(ApplyBg(left + line));
        for (var i = 0; i < PaddingY; i++) result.Add(ApplyBg(""));
        return result;
    }
}

public class Stack : Container, ILayoutNodeProvider
{
    protected readonly List<StackEntry> Entries = new();
    protected readonly int Gap;
    protected readonly string Align;
    protected virtual string LayoutType => "stretch";
    public Stack(IEnumerable<IComponent>? children = null, int gap = 0, string align = "stretch")
    {
        Gap = Math.Max(0, gap); Align = align;
        if (children is not null) foreach (var c in children) AddChild(c);
    }
    public void AddChild(IComponent child, StackEntryOptions? options = null)
    {
        base.AddChild(child);
        Entries.Add(new StackEntry
        {
            Component = child,
            Basis = options?.Basis ?? (options?.BasisAuto == true ? null : null),
            Grow = Math.Max(0, options?.Grow ?? 0),
            Shrink = Math.Max(0, options?.Shrink ?? 1),
            MinSize = Math.Max(0, options?.MinSize ?? 0),
            MaxSize = options?.MaxSize ?? int.MaxValue,
            Visible = options?.Visible,
        });
    }
    public override void RemoveChild(IComponent component) { base.RemoveChild(component); Entries.RemoveAll(e => ReferenceEquals(e.Component, component)); }
    public override void Clear() { base.Clear(); Entries.Clear(); }
    public virtual ILayoutNode? GetLayoutNode() => new StackLayoutNode { Type = LayoutType, Entries = Entries, Gap = Gap, Align = Align };
}

public sealed class VStack : Stack
{
    protected override string LayoutType => "vstack";
    public VStack(IEnumerable<IComponent>? children = null, int gap = 0) : base(children, gap) { }
    public override IReadOnlyList<string> Render(int width)
    {
        var viewport = new LayoutViewport { Width = Math.Max(1, width), Height = int.MaxValue };
        var entries = Entries.Where(e => e.Visible?.Invoke(viewport) ?? true).ToList();
        var rendered = entries.Select(e => e.Component.Render(viewport.Width)).ToList();
        var sizes = TuiLayout.AllocateStackSizes(entries, rendered.Select(r => r.Count).ToList(), null, Gap);
        var lines = new List<string>();
        for (var i = 0; i < entries.Count; i++)
        {
            if (i > 0) for (var g = 0; g < Gap; g++) lines.Add("");
            var childLines = rendered[i].Take(sizes[i]).ToList();
            lines.AddRange(childLines);
            for (var p = childLines.Count; p < sizes[i]; p++) lines.Add("");
        }
        return lines;
    }
}

public sealed class HStack : Stack
{
    protected override string LayoutType => "hstack";
    public HStack(IEnumerable<IComponent>? children = null, int gap = 0, string align = "stretch") : base(children, gap, align) { }
    public override IReadOnlyList<string> Render(int width)
    {
        var safeWidth = Math.Max(1, width);
        var viewport = new LayoutViewport { Width = safeWidth, Height = int.MaxValue };
        var entries = Entries.Where(e => e.Visible?.Invoke(viewport) ?? true).ToList();
        if (entries.Count == 0) return Array.Empty<string>();
        var intrinsicWidths = entries.Select(e =>
        {
            var lines = e.Component.Render(safeWidth);
            return lines.Count == 0 ? 0 : lines.Max(l => AnsiWidth.VisibleWidth(l));
        }).ToList();
        var widths = TuiLayout.AllocateStackSizes(entries, intrinsicWidths, safeWidth, Gap);
        var rendered = entries.Select((e, i) => widths[i] == 0 ? Array.Empty<string>() : e.Component.Render(widths[i]).ToArray()).ToList();
        var height = rendered.Max(r => r.Length);
        var result = Enumerable.Repeat("", height).ToList();
        var x = 0;
        for (var i = 0; i < rendered.Count; i++)
        {
            var lines = rendered[i];
            var childWidth = widths[i];
            var offset = Align == "center" ? (height - lines.Length) / 2 : Align == "end" ? height - lines.Length : 0;
            for (var row = 0; row < lines.Length; row++)
            {
                var target = row + offset;
                if (target < 0 || target >= result.Count) continue;
                result[target] = AnsiWidth.CompositeTuiLine(result[target], lines[row], x, childWidth, safeWidth);
            }
            x += childWidth + Gap;
        }
        return result;
    }
}

public class Loader : Text
{
    private List<string> _frames;
    private int _currentFrame;
    private readonly Func<string, string> _spinnerColorFn;
    private readonly Func<string, string> _messageColorFn;
    private readonly string _message;
    private readonly bool _renderIndicatorVerbatim;
    private readonly int _intervalMs;
    private readonly ITui? _ui;
    public Loader(ITui? ui, Func<string, string> spinnerColorFn, Func<string, string> messageColorFn, string message = "Loading...", IEnumerable<string>? frames = null, int intervalMs = 80)
        : base("", 1, 0)
    {
        _ui = ui; _spinnerColorFn = spinnerColorFn; _messageColorFn = messageColorFn; _message = message;
        _renderIndicatorVerbatim = frames is not null;
        _frames = frames?.ToList() ?? new List<string> { "⠋", "⠙", "⠹", "⠸", "⠼", "⠴", "⠦", "⠧", "⠇", "⠏" };
        _intervalMs = intervalMs > 0 ? intervalMs : 80;
        UpdateDisplay();
    }
    public override IReadOnlyList<string> Render(int width) => new[] { "" }.Concat(base.Render(width)).ToList();
    public void SetFrame(int frame) { _currentFrame = _frames.Count == 0 ? 0 : ((frame % _frames.Count) + _frames.Count) % _frames.Count; UpdateDisplay(); }
    public void SetMessage(string message) { var field = typeof(Loader).GetField("_message", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance); field?.SetValue(this, message); UpdateDisplay(); }
    private string RenderedIndicator()
    {
        var frame = _frames.Count > 0 ? _frames[_currentFrame % _frames.Count] : "";
        return _renderIndicatorVerbatim ? frame : _spinnerColorFn(frame);
    }
    private void UpdateDisplay()
    {
        var rf = RenderedIndicator();
        var ind = rf.Length > 0 ? rf + " " : "";
        // message field may have been changed
        var msg = (string)(typeof(Loader).GetField("_message", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)?.GetValue(this) ?? _message);
        SetText(ind + _messageColorFn(msg));
    }
}

public sealed class CancellableLoader : Loader
{
    public Action? OnAbort { get; set; }
    public bool Aborted { get; private set; }
    public CancellableLoader(ITui? ui, Func<string, string> spinner, Func<string, string> message, string text = "Loading...", IEnumerable<string>? frames = null)
        : base(ui, spinner, message, text, frames) { }
    public override void HandleInput(string data)
    {
        if (TuiKeybindings.Matches(data, "tui.select.cancel")) { Aborted = true; OnAbort?.Invoke(); }
    }
}

public sealed class MouseRegion : ComponentBase
{
    private readonly IComponent _child;
    private readonly Action<TuiMouseEvent> _onMouse;
    public MouseRegion(IComponent child, Action<TuiMouseEvent> onMouse) { _child = child; _onMouse = onMouse; }
    public override IReadOnlyList<string> Render(int width) => _child.Render(width);
    public override void HandleMouse(TuiMouseEvent ev) => _onMouse(ev);
    public override void Invalidate() => _child.Invalidate();
}

public sealed class SelectItem
{
    public string Value { get; init; } = "";
    public string Label { get; init; } = "";
    public string? Description { get; init; }
}

public sealed class SelectListTheme
{
    public Func<string, string> SelectedPrefix { get; init; } = s => s;
    public Func<string, string> SelectedText { get; init; } = s => s;
    public Func<string, string> Description { get; init; } = s => s;
    public Func<string, string> ScrollInfo { get; init; } = s => s;
    public Func<string, string> NoMatch { get; init; } = s => s;
    public static SelectListTheme Plain { get; } = new();
}

public sealed class SelectList : ComponentBase
{
    private readonly List<SelectItem> _items;
    private List<SelectItem> _filtered;
    private int _selectedIndex;
    private readonly int _maxVisible;
    private readonly SelectListTheme _theme;
    private readonly int? _minPrimaryColumnWidth;
    private readonly int? _maxPrimaryColumnWidth;
    private readonly Func<string, int, int, SelectItem, bool, string>? _truncatePrimary;
    public Action<SelectItem>? OnSelect { get; set; }
    public Action? OnCancel { get; set; }
    public Action<SelectItem>? OnSelectionChange { get; set; }
    public override bool CapturesViewportInput => true;
    public int SelectedIndex => _selectedIndex;
    public SelectList(IEnumerable<SelectItem> items, int maxVisible, SelectListTheme theme, int? minPrimaryColumnWidth = null, int? maxPrimaryColumnWidth = null, Func<string, int, int, SelectItem, bool, string>? truncatePrimary = null)
    {
        _items = items.ToList(); _filtered = _items.ToList(); _maxVisible = maxVisible; _theme = theme;
        _minPrimaryColumnWidth = minPrimaryColumnWidth; _maxPrimaryColumnWidth = maxPrimaryColumnWidth; _truncatePrimary = truncatePrimary;
    }
    public void SetFilter(string filter)
    {
        _filtered = _items.Where(i => i.Value.StartsWith(filter, StringComparison.OrdinalIgnoreCase)).ToList();
        _selectedIndex = 0;
    }
    public void SetSelectedIndex(int index) => _selectedIndex = Math.Max(0, Math.Min(index, _filtered.Count - 1));
    public SelectItem? GetSelectedItem() => _selectedIndex >= 0 && _selectedIndex < _filtered.Count ? _filtered[_selectedIndex] : null;
    private (int Start, int End) GetVisibleRange()
    {
        var start = Math.Max(0, Math.Min(_selectedIndex - _maxVisible / 2, _filtered.Count - _maxVisible));
        return (start, Math.Min(start + _maxVisible, _filtered.Count));
    }
    public override void HandleInput(string data)
    {
        var pageIndex = TuiKeybindings.GetSelectPageIndex(data, _selectedIndex, _filtered.Count, _maxVisible);
        if (TuiKeybindings.Matches(data, "tui.select.up")) { _selectedIndex = _selectedIndex == 0 ? _filtered.Count - 1 : _selectedIndex - 1; Notify(); }
        else if (TuiKeybindings.Matches(data, "tui.select.down")) { _selectedIndex = _selectedIndex == _filtered.Count - 1 ? 0 : _selectedIndex + 1; Notify(); }
        else if (pageIndex is not null) { if (_filtered.Count == 0 || pageIndex.Value == _selectedIndex) return; _selectedIndex = pageIndex.Value; Notify(); }
        else if (TuiKeybindings.Matches(data, "tui.select.confirm")) { var item = GetSelectedItem(); if (item is not null) OnSelect?.Invoke(item); }
        else if (TuiKeybindings.Matches(data, "tui.select.cancel")) OnCancel?.Invoke();
    }
    private void Notify() { var item = GetSelectedItem(); if (item is not null) OnSelectionChange?.Invoke(item); }
    private int GetPrimaryColumnWidth()
    {
        var rawMin = _minPrimaryColumnWidth ?? _maxPrimaryColumnWidth ?? 32;
        var rawMax = _maxPrimaryColumnWidth ?? _minPrimaryColumnWidth ?? 32;
        var min = Math.Max(1, Math.Min(rawMin, rawMax));
        var max = Math.Max(1, Math.Max(rawMin, rawMax));
        var widest = _filtered.Count == 0 ? 0 : _filtered.Max(i => AnsiWidth.VisibleWidth(DisplayValue(i)) + 2);
        return Math.Max(min, Math.Min(widest, max));
    }
    private static string DisplayValue(SelectItem item) => !string.IsNullOrEmpty(item.Label) ? item.Label : item.Value;
    private string TruncatePrimary(SelectItem item, bool selected, int maxWidth, int columnWidth)
    {
        var display = DisplayValue(item);
        var truncated = _truncatePrimary is not null ? _truncatePrimary(display, maxWidth, columnWidth, item, selected) : AnsiWidth.TruncateToWidth(display, maxWidth, "");
        return AnsiWidth.TruncateToWidth(truncated, maxWidth, "");
    }
    private string RenderItem(SelectItem item, bool selected, int width, string? desc, int primaryWidth)
    {
        var prefix = selected ? "→ " : "  ";
        var prefixWidth = AnsiWidth.VisibleWidth(prefix);
        if (!string.IsNullOrEmpty(desc) && width > 40)
        {
            var effectivePrimary = Math.Max(1, Math.Min(primaryWidth, width - prefixWidth - 4));
            var maxPrimary = Math.Max(1, effectivePrimary - 2);
            var truncatedValue = TruncatePrimary(item, selected, maxPrimary, effectivePrimary);
            var truncatedWidth = AnsiWidth.VisibleWidth(truncatedValue);
            var spacing = new string(' ', Math.Max(1, effectivePrimary - truncatedWidth));
            var descStart = prefixWidth + truncatedWidth + spacing.Length;
            var remaining = width - descStart - 2;
            if (remaining > 10)
            {
                var truncatedDesc = AnsiWidth.TruncateToWidth(desc, remaining, "");
                if (selected) return _theme.SelectedText(prefix + truncatedValue + spacing + truncatedDesc);
                return prefix + truncatedValue + _theme.Description(spacing + truncatedDesc);
            }
        }
        var maxW = width - prefixWidth - 2;
        var tv = TruncatePrimary(item, selected, maxW, maxW);
        if (selected) return _theme.SelectedText(prefix + tv);
        return prefix + tv;
    }
    public override IReadOnlyList<string> Render(int width)
    {
        var lines = new List<string>();
        if (_filtered.Count == 0) { lines.Add(_theme.NoMatch("  No matching commands")); return lines; }
        var primaryWidth = GetPrimaryColumnWidth();
        var (start, end) = GetVisibleRange();
        for (var i = start; i < end; i++)
        {
            var item = _filtered[i];
            var desc = item.Description is null ? null : Regex.Replace(item.Description, @"[\r\n]+", " ").Trim();
            lines.Add(RenderItem(item, i == _selectedIndex, width, desc, primaryWidth));
        }
        if (start > 0 || end < _filtered.Count)
        {
            var scrollText = $"  ({_selectedIndex + 1}/{_filtered.Count})";
            lines.Add(_theme.ScrollInfo(AnsiWidth.TruncateToWidth(scrollText, width - 2, "")));
        }
        return lines;
    }
}

public sealed class SettingItem
{
    public string Id { get; init; } = "";
    public string Label { get; init; } = "";
    public string? Description { get; init; }
    public string CurrentValue { get; set; } = "";
    public string[]? Values { get; init; }
    public Func<string, Action<string?, string?>, IComponent>? Submenu { get; init; }
}

public sealed class SettingsListTheme
{
    public Func<string, bool, string> Label { get; init; } = (s, _) => s;
    public Func<string, bool, string> Value { get; init; } = (s, _) => s;
    public Func<string, string> Description { get; init; } = s => s;
    public string Cursor { get; init; } = "→ ";
    public Func<string, string> Hint { get; init; } = s => s;
    public static SettingsListTheme Plain { get; } = new();
}

public sealed class SettingsList : ComponentBase
{
    private readonly List<SettingItem> _items;
    private List<SettingItem> _filtered;
    private readonly SettingsListTheme _theme;
    private int _selectedIndex;
    private readonly int _maxVisible;
    private readonly Action<string, string> _onChange;
    private readonly Action _onCancel;
    private readonly bool _searchEnabled;
    private readonly Input? _searchInput;
    private IComponent? _submenuComponent;
    private int? _submenuItemIndex;
    private string? _navigateAfterClose;
    public override bool CapturesViewportInput => true;
    public SettingsList(IEnumerable<SettingItem> items, int maxVisible, SettingsListTheme theme, Action<string, string> onChange, Action onCancel, bool enableSearch = false)
    {
        _items = items.ToList(); _filtered = _items; _theme = theme; _maxVisible = maxVisible;
        _onChange = onChange; _onCancel = onCancel; _searchEnabled = enableSearch;
        if (enableSearch) _searchInput = new Input();
    }
    public void UpdateValue(string id, string newValue) { var item = _items.FirstOrDefault(i => i.Id == id); if (item is not null) item.CurrentValue = newValue; }
    public void SelectItem(string id)
    {
        var items = _searchEnabled ? _filtered : _items;
        var index = items.FindIndex(i => i.Id == id);
        if (index != -1) _selectedIndex = index;
    }
    public override void Invalidate() => _submenuComponent?.Invalidate();
    public override IReadOnlyList<string> Render(int width) => _submenuComponent is not null ? _submenuComponent.Render(width) : RenderMainList(width);
    private List<SettingItem> DisplayItems() => _searchEnabled ? _filtered : _items;
    private (int Start, int End) GetVisibleRange(List<SettingItem> display)
    {
        var start = Math.Max(0, Math.Min(_selectedIndex - _maxVisible / 2, display.Count - _maxVisible));
        return (start, Math.Min(start + _maxVisible, display.Count));
    }
    private List<string> RenderMainList(int width)
    {
        var lines = new List<string>();
        if (_searchEnabled && _searchInput is not null) { lines.AddRange(_searchInput.Render(width)); lines.Add(""); }
        if (_items.Count == 0)
        {
            lines.Add(_theme.Hint("  No settings available"));
            if (_searchEnabled) AddHintLine(lines, width);
            return lines;
        }
        var display = DisplayItems();
        if (display.Count == 0)
        {
            lines.Add(AnsiWidth.TruncateToWidth(_theme.Hint("  No matching settings"), width));
            AddHintLine(lines, width);
            return lines;
        }
        var (start, end) = GetVisibleRange(display);
        var maxLabelWidth = Math.Min(36, _items.Count == 0 ? 0 : _items.Max(i => AnsiWidth.VisibleWidth(i.Label)));
        for (var i = start; i < end; i++)
        {
            var item = display[i];
            var selected = i == _selectedIndex;
            var prefix = selected ? _theme.Cursor : "  ";
            var prefixWidth = AnsiWidth.VisibleWidth(prefix);
            var labelPadded = item.Label + new string(' ', Math.Max(0, maxLabelWidth - AnsiWidth.VisibleWidth(item.Label)));
            var labelText = _theme.Label(labelPadded, selected);
            const string separator = "  ";
            var used = prefixWidth + maxLabelWidth + 2;
            var valueMaxWidth = width - used - 2;
            var valueText = _theme.Value(AnsiWidth.TruncateToWidth(item.CurrentValue, valueMaxWidth, ""), selected);
            lines.Add(AnsiWidth.TruncateToWidth(prefix + labelText + separator + valueText, width));
        }
        if (start > 0 || end < display.Count)
            lines.Add(_theme.Hint(AnsiWidth.TruncateToWidth($"  ({_selectedIndex + 1}/{display.Count})", width - 2, "")));
        var selectedItem = display[_selectedIndex];
        if (!string.IsNullOrEmpty(selectedItem.Description))
        {
            lines.Add("");
            foreach (var line in AnsiWidth.WrapTextWithAnsi(selectedItem.Description, width - 4)) lines.Add(_theme.Description("  " + line));
        }
        AddHintLine(lines, width);
        return lines;
    }
    public override void HandleInput(string data)
    {
        if (_submenuComponent is not null) { _submenuComponent.HandleInput(data); return; }
        var display = DisplayItems();
        var pageIndex = TuiKeybindings.GetSelectPageIndex(data, _selectedIndex, display.Count, _maxVisible);
        if (TuiKeybindings.Matches(data, "tui.select.up")) { if (display.Count == 0) return; _selectedIndex = _selectedIndex == 0 ? display.Count - 1 : _selectedIndex - 1; }
        else if (TuiKeybindings.Matches(data, "tui.select.down")) { if (display.Count == 0) return; _selectedIndex = _selectedIndex == display.Count - 1 ? 0 : _selectedIndex + 1; }
        else if (pageIndex is not null) { if (display.Count == 0) return; _selectedIndex = pageIndex.Value; }
        else if (TuiKeybindings.Matches(data, "tui.select.confirm") || (data == " " && (!_searchEnabled || _searchInput?.GetValue().Length == 0))) ActivateItem();
        else if (TuiKeybindings.Matches(data, "tui.select.cancel")) _onCancel();
        else if (_searchEnabled && _searchInput is not null)
        {
            var prev = _searchInput.GetValue();
            _searchInput.HandleInput(data);
            var q = _searchInput.GetValue();
            if (q != prev) { _filtered = TuiFuzzy.FuzzyFilter(_items, q, i => i.Label); _selectedIndex = 0; }
        }
    }
    private void ActivateItem()
    {
        var display = DisplayItems();
        if (_selectedIndex < 0 || _selectedIndex >= display.Count) return;
        var item = display[_selectedIndex];
        if (item.Submenu is not null)
        {
            _submenuItemIndex = _selectedIndex;
            _submenuComponent = item.Submenu(item.CurrentValue, (selectedValue, navigateTo) =>
            {
                if (selectedValue is not null) { item.CurrentValue = selectedValue; _onChange(item.Id, selectedValue); }
                if (navigateTo is not null) _navigateAfterClose = navigateTo;
                CloseSubmenu();
            });
        }
        else if (item.Values is { Length: > 0 })
        {
            var currentIndex = Array.IndexOf(item.Values, item.CurrentValue);
            var next = item.Values[(currentIndex + 1) % item.Values.Length];
            item.CurrentValue = next;
            _onChange(item.Id, next);
        }
    }
    private void CloseSubmenu()
    {
        _submenuComponent = null;
        if (_navigateAfterClose is not null) { var id = _navigateAfterClose; _navigateAfterClose = null; _submenuItemIndex = null; SelectItem(id); ActivateItem(); }
        else if (_submenuItemIndex is not null) { _selectedIndex = _submenuItemIndex.Value; _submenuItemIndex = null; }
    }
    private void AddHintLine(List<string> lines, int width)
    {
        var confirm = string.Join("/", TuiKeybindings.GetKeys("tui.select.confirm").Concat(new[] { "space" }));
        var keysHint = $"{confirm} to change · {string.Join("/", TuiKeybindings.GetKeys("tui.select.cancel"))} to cancel";
        lines.Add("");
        lines.Add(AnsiWidth.TruncateToWidth(_theme.Hint(_searchEnabled ? $"  Type to search · {keysHint}" : $"  {keysHint}"), width));
    }
    private static List<T> FuzzyFilter<T>(IEnumerable<T> items, string query, Func<T, string> getText)
    {
        if (string.IsNullOrWhiteSpace(query)) return items.ToList();
        return items.Where(i => getText(i).Contains(query, StringComparison.OrdinalIgnoreCase)).ToList();
    }
}

public sealed class ScrollView : Container, ILayoutNodeProvider
{
    private readonly IComponent _child;
    public bool FollowEnd { get; }
    public bool Primary { get; }
    public string Overscroll { get; }
    public Func<string, string> ScrollbarTrackStyle { get; }
    public Func<string, string> ScrollbarThumbStyle { get; }
    private string _scrollbar;
    private double _scrollbarHideDelayMs;
    private int _currentScrollTop;
    private int _contentHeight;
    private int _currentViewportHeight;
    private bool _followingEnd;
    private bool _followSuppressedAtEnd;
    private Action? _requestRenderCallback;
    private bool _transientScrollbarVisible;
    private bool _scrollbarActive;
    public int ScrollTop => _currentScrollTop;
    public bool IsFollowingEnd => _followingEnd;
    public int ViewportHeight => _currentViewportHeight;
    public string Scrollbar => _scrollbar;
    public bool IsScrollbarVisible => _scrollbar == "always" ? _currentViewportHeight > 0 : _scrollbar == "auto" && _contentHeight > _currentViewportHeight && _transientScrollbarVisible;
    public bool IsScrollbarActive => _scrollbarActive;
    public ScrollView(IComponent component, bool followEnd = false, bool primary = false, string overscroll = "chain", string scrollbar = "hidden",
        Func<string, string>? trackStyle = null, Func<string, string>? thumbStyle = null, double scrollbarHideDelayMs = 1000)
    {
        _child = component; FollowEnd = followEnd; _followingEnd = followEnd; Primary = primary; Overscroll = overscroll; _scrollbar = scrollbar;
        ScrollbarTrackStyle = trackStyle ?? (t => $"\x1b[90m{t}\x1b[39m");
        ScrollbarThumbStyle = thumbStyle ?? (t => $"\x1b[37m{t}\x1b[39m");
        _scrollbarHideDelayMs = Math.Max(0, Math.Floor(scrollbarHideDelayMs));
        Children.Add(component);
    }
    public int GetContentWidth(int width) => _scrollbar == "always" && width > 1 ? width - 1 : width;
    public void SetScrollbar(string scrollbar) { if (scrollbar == _scrollbar) return; _scrollbar = scrollbar; _requestRenderCallback?.Invoke(); }
    public void SetScrollbarActive(bool active) { if (active == _scrollbarActive) return; _scrollbarActive = active; if (_scrollbar == "auto" && _contentHeight > _currentViewportHeight) _transientScrollbarVisible = true; _requestRenderCallback?.Invoke(); }
    public void ScrollTo(int scrollTop, bool disableFollow = false)
    {
        var maxScrollTop = Math.Max(0, _contentHeight - _currentViewportHeight);
        var next = Math.Max(0, Math.Min(maxScrollTop, scrollTop));
        var nextSuppressed = disableFollow && next == maxScrollTop;
        var nextFollowing = !nextSuppressed && FollowEnd && next == maxScrollTop;
        if (next == _currentScrollTop && nextFollowing == _followingEnd && nextSuppressed == _followSuppressedAtEnd) return;
        var moved = next != _currentScrollTop;
        _currentScrollTop = next; _followingEnd = nextFollowing; _followSuppressedAtEnd = nextSuppressed;
        if (moved && _scrollbar == "auto" && _contentHeight > _currentViewportHeight) _transientScrollbarVisible = true;
        _requestRenderCallback?.Invoke();
    }
    public int ScrollBy(int lines)
    {
        var requested = lines;
        if (requested == 0) return 0;
        var maxScrollTop = Math.Max(0, _contentHeight - _currentViewportHeight);
        var start = _followingEnd ? maxScrollTop : _currentScrollTop;
        var next = Math.Max(0, Math.Min(maxScrollTop, start + requested));
        var moved = next - start;
        var wasFollowing = _followingEnd;
        _currentScrollTop = next;
        _followingEnd = FollowEnd && next == maxScrollTop;
        _followSuppressedAtEnd = false;
        if (moved != 0 || _followingEnd != wasFollowing) _requestRenderCallback?.Invoke();
        return requested - moved;
    }
    public void ScrollToStart()
    {
        var changed = _currentScrollTop != 0 || _followingEnd != (FollowEnd && _contentHeight <= _currentViewportHeight);
        _currentScrollTop = 0; _followingEnd = FollowEnd && _contentHeight <= _currentViewportHeight; _followSuppressedAtEnd = false;
        if (changed) _requestRenderCallback?.Invoke();
    }
    public void ScrollToEnd()
    {
        var next = Math.Max(0, _contentHeight - _currentViewportHeight);
        var changed = _currentScrollTop != next || _followingEnd != FollowEnd;
        _currentScrollTop = next; _followingEnd = FollowEnd; _followSuppressedAtEnd = false;
        if (changed) _requestRenderCallback?.Invoke();
    }
    public void UpdateLayout(int contentHeight, int viewportHeight, Action requestRender)
    {
        _contentHeight = Math.Max(0, contentHeight); _currentViewportHeight = Math.Max(0, viewportHeight); _requestRenderCallback = requestRender;
        var maxScrollTop = Math.Max(0, _contentHeight - _currentViewportHeight);
        if (_followingEnd) _currentScrollTop = maxScrollTop;
        else _currentScrollTop = Math.Max(0, Math.Min(_currentScrollTop, maxScrollTop));
        if (_currentScrollTop < maxScrollTop) _followSuppressedAtEnd = false;
        if (FollowEnd && _currentScrollTop == maxScrollTop && !_followSuppressedAtEnd) _followingEnd = true;
        if (_contentHeight <= _currentViewportHeight) _transientScrollbarVisible = false;
    }
    public override IReadOnlyList<string> Render(int width)
    {
        var contentWidth = GetContentWidth(width);
        var lines = _child.Render(contentWidth);
        return contentWidth == width ? lines : lines.Select(l => l + " ").ToList();
    }
    public ILayoutNode GetLayoutNode() => new ScrollLayoutNode { Component = _child, State = this };
}

public sealed class ImageComponent : ComponentBase
{
    private readonly string _base64Data;
    private readonly string _mimeType;
    private readonly ImageDimensions _dimensions;
    private readonly Func<string, string> _fallbackColor;
    private readonly int? _maxWidthCells;
    private readonly int? _maxHeightCells;
    private readonly string? _filename;
    public int? ImageId { get; private set; }
    public ImageComponent(string base64Data, string mimeType, Func<string, string>? fallbackColor = null, int? maxWidthCells = null, int? maxHeightCells = null, string? filename = null, int? imageId = null, ImageDimensions? dimensions = null)
    {
        _base64Data = base64Data; _mimeType = mimeType; _fallbackColor = fallbackColor ?? (s => s); _maxWidthCells = maxWidthCells; _maxHeightCells = maxHeightCells; _filename = filename; ImageId = imageId;
        _dimensions = dimensions ?? TerminalImage.GetImageDimensions(base64Data, mimeType) ?? new ImageDimensions(800, 600);
    }
    public override IReadOnlyList<string> Render(int width)
    {
        var maxWidth = Math.Max(1, Math.Min(width - 2, _maxWidthCells ?? 60));
        var cell = TerminalImage.GetCellDimensions();
        var defaultMaxHeight = Math.Max(1, (int)Math.Ceiling((double)maxWidth * cell.WidthPx / cell.HeightPx));
        var maxHeight = _maxHeightCells ?? defaultMaxHeight;
        var caps = TerminalImage.GetCapabilities();
        var fallback = TerminalImage.ImageFallback(_mimeType, _dimensions, _filename);
        if (!string.IsNullOrEmpty(caps.Images))
        {
            if (caps.Images == "kitty" && ImageId is null) ImageId = TerminalImage.AllocateImageId();
            var result = TerminalImage.RenderImage(_base64Data, _dimensions, new ImageRenderOptions { MaxWidthCells = maxWidth, MaxHeightCells = maxHeight, ImageId = ImageId, MoveCursor = false });
            if (result is not null)
            {
                if (result.ImageId is int rid) ImageId = rid;
                if (caps.Images == "kitty")
                {
                    var lines = new List<string> { result.Sequence };
                    for (var i = 0; i < result.Rows - 1; i++) lines.Add("");
                    return lines;
                }
                var iterm = new List<string>();
                for (var i = 0; i < result.Rows - 1; i++) iterm.Add("");
                var offset = result.Rows - 1;
                iterm.Add((offset > 0 ? $"\x1b[{offset}A" : "") + result.Sequence);
                return iterm;
            }
        }
        return new[] { AnsiWidth.TruncateToWidth(_fallbackColor(fallback), width) };
    }
}

public sealed class MarkdownTheme
{
    public Func<string, string> Heading { get; init; } = s => s;
    public Func<string, string> Link { get; init; } = s => s;
    public Func<string, string> LinkUrl { get; init; } = s => s;
    public Func<string, string> Code { get; init; } = s => s;
    public Func<string, string> CodeBlock { get; init; } = s => s;
    public Func<string, string> CodeBlockBorder { get; init; } = s => s;
    public Func<string, string> Quote { get; init; } = s => s;
    public Func<string, string> QuoteBorder { get; init; } = s => s;
    public Func<string, string> Hr { get; init; } = s => s;
    public Func<string, string> ListBullet { get; init; } = s => s;
    public Func<string, string> Bold { get; init; } = s => s;
    public Func<string, string> Italic { get; init; } = s => s;
    public Func<string, string> Strikethrough { get; init; } = s => s;
    public Func<string, string> Underline { get; init; } = s => s;
    public Func<string, string?, IReadOnlyList<string>>? HighlightCode { get; init; }
    public string? CodeBlockIndent { get; init; }
    public Func<string, string?>? ResolveLink { get; init; }
    public bool ShowLinkUrls { get; init; }
    public static MarkdownTheme Plain { get; } = new();
}

public sealed class Markdown : ComponentBase
{
    private string _text;
    private readonly int _paddingX;
    private readonly int _paddingY;
    private readonly MarkdownTheme _theme;
    private readonly Func<string, string>? _color;
    private readonly Func<string, string>? _bgColor;
    private readonly bool _bold, _italic, _strike, _underline;
    public string Value { get => _text; set => _text = value; }
    public Markdown(string text, int paddingX, int paddingY, MarkdownTheme theme, Func<string, string>? color = null, Func<string, string>? bgColor = null,
        bool bold = false, bool italic = false, bool strikethrough = false, bool underline = false)
    { _text = text; _paddingX = paddingX; _paddingY = paddingY; _theme = theme; _color = color; _bgColor = bgColor; _bold = bold; _italic = italic; _strike = strikethrough; _underline = underline; }
    public void SetText(string text) => _text = text;
    private string ApplyDefaultStyle(string text)
    {
        var styled = _color is not null ? _color(text) : text;
        if (_bold) styled = _theme.Bold(styled);
        if (_italic) styled = _theme.Italic(styled);
        if (_strike) styled = _theme.Strikethrough(styled);
        if (_underline) styled = _theme.Underline(styled);
        return styled;
    }
    private string RenderInline(string text, Func<string, string> apply, string stylePrefix)
    {
        var result = new StringBuilder();
        var i = 0;
        while (i < text.Length)
        {
            if (text[i] == '\\' && i + 1 < text.Length && "\\`*_{}[]()#+-.!~|<>".Contains(text[i + 1])) { result.Append(apply(text[i + 1].ToString())); i += 2; continue; }
            if (text.AsSpan(i).StartsWith("**") || text.AsSpan(i).StartsWith("__"))
            {
                var delim = text.Substring(i, 2);
                var end = text.IndexOf(delim, i + 2, StringComparison.Ordinal);
                if (end > i + 2)
                {
                    var inner = RenderInline(text[(i + 2)..end], apply, stylePrefix);
                    result.Append(_theme.Bold(inner)).Append(stylePrefix);
                    i = end + 2; continue;
                }
            }
            if (text.AsSpan(i).StartsWith("~~"))
            {
                var end = text.IndexOf("~~", i + 2, StringComparison.Ordinal);
                if (end > i + 2 && !char.IsWhiteSpace(text[i + 2]) && !char.IsWhiteSpace(text[end - 1]))
                {
                    var inner = RenderInline(text[(i + 2)..end], apply, stylePrefix);
                    result.Append(_theme.Strikethrough(inner)).Append(stylePrefix);
                    i = end + 2; continue;
                }
            }
            if (text[i] == '*')
            {
                var end = text.IndexOf('*', i + 1);
                if (end > i + 1 && !char.IsWhiteSpace(text[i + 1]))
                {
                    var inner = RenderInline(text[(i + 1)..end], apply, stylePrefix);
                    result.Append(_theme.Italic(inner)).Append(stylePrefix);
                    i = end + 1; continue;
                }
            }
            if (text[i] == '`')
            {
                var end = text.IndexOf('`', i + 1);
                if (end > i + 1)
                {
                    result.Append(_theme.Code(text[(i + 1)..end])).Append(stylePrefix);
                    i = end + 1; continue;
                }
            }
            if (text[i] == '[')
            {
                var close = text.IndexOf(']', i + 1);
                if (close > i + 1 && close + 1 < text.Length && text[close + 1] == '(')
                {
                    var urlClose = text.IndexOf(')', close + 2);
                    if (urlClose > close + 2)
                    {
                        var linkText = text[(i + 1)..close];
                        var href = text[(close + 2)..urlClose];
                        var url = _theme.ResolveLink is not null ? _theme.ResolveLink(href) : (Regex.IsMatch(href, "^(https?|mailto|file):", RegexOptions.IgnoreCase) ? href : null);
                        var clickable = url is not null && TerminalImage.GetCapabilities().Hyperlinks == true;
                        var showTarget = (!clickable || _theme.ShowLinkUrls) && linkText != href && "mailto:" + linkText != href;
                        var target = showTarget ? _theme.LinkUrl($" ({href})") : "";
                        if (url is null) result.Append(RenderInline(linkText, apply, stylePrefix) + target + stylePrefix);
                        else
                        {
                            var styledLink = _theme.Link(_theme.Underline(RenderInline(linkText, apply, stylePrefix)));
                            result.Append(clickable ? TerminalImage.Hyperlink(styledLink, url) : styledLink).Append(target).Append(stylePrefix);
                        }
                        i = urlClose + 1; continue;
                    }
                }
            }
            if (text[i] == '<')
            {
                var close = text.IndexOf('>', i + 1);
                if (close > i)
                {
                    var raw = text[i..(close + 1)];
                    if (raw.StartsWith("<!--")) { var ce = text.IndexOf("-->", i, StringComparison.Ordinal); if (ce >= 0) { i = ce + 3; continue; } }
                    result.Append(apply(raw)); i = close + 1; continue;
                }
            }
            var next = text.IndexOfAny(new[] { '\\', '*', '_', '`', '[', '<', '~' }, i + 1);
            var endPlain = next < 0 ? text.Length : next;
            result.Append(apply(text[i..endPlain]));
            i = endPlain;
        }
        var s = result.ToString();
        while (stylePrefix.Length > 0 && s.EndsWith(stylePrefix, StringComparison.Ordinal)) s = s[..^stylePrefix.Length];
        return s;
    }
    private List<string> RenderInlineLines(string text, Func<string, string> apply, string stylePrefix)
    {
        var rendered = RenderInline(text, apply, stylePrefix);
        return rendered.Split('\n').ToList();
    }
    private void RenderBlockToken(List<string> outLines, string[] lines, ref int index, int width, int contentWidth, Func<string, string> apply, string stylePrefix)
    {
        var line = lines[index];
        if (line.StartsWith("```", StringComparison.Ordinal))
        {
            var lang = line[3..].Trim();
            outLines.Add(_theme.CodeBlockBorder($"```{lang}"));
            var codeLines = new List<string>();
            index++;
            while (index < lines.Length && !lines[index].StartsWith("```", StringComparison.Ordinal)) { codeLines.Add(lines[index]); index++; }
            index++; // closing fence (or EOF)
            var code = string.Join("\n", codeLines);
            if (_theme.HighlightCode is not null)
            {
                foreach (var hl in _theme.HighlightCode(code, lang)) outLines.Add((_theme.CodeBlockIndent ?? "  ") + hl);
            }
            else
            {
                foreach (var cl in codeLines) outLines.Add($"{_theme.CodeBlockIndent ?? "  "}{_theme.CodeBlock(cl)}");
            }
            outLines.Add(_theme.CodeBlockBorder("```"));
            if (index < lines.Length && !string.IsNullOrWhiteSpace(lines[index])) outLines.Add("");
            index--;
            return;
        }
        var heading = Regex.Match(line, "^(#{1,6})\\s+(.*)$");
        if (heading.Success)
        {
            var level = heading.Groups[1].Length;
            Func<string, string> headingStyle = level == 1 ? (t => _theme.Heading(_theme.Bold(_theme.Underline(t)))) : (t => _theme.Heading(_theme.Bold(t)));
            var prefixSentinel = headingStyle("\0"); var prefix = prefixSentinel[..prefixSentinel.IndexOf('\0')];
            var headingText = RenderInline(heading.Groups[2].Value.Trim(), headingStyle, prefix);
            outLines.Add(level >= 3 ? headingStyle(new string('#', level) + " ") + headingText : headingText);
            if (index + 1 < lines.Length && !string.IsNullOrWhiteSpace(lines[index + 1])) outLines.Add("");
            return;
        }
        if (Regex.IsMatch(line, @"^\s*(?:---+|\*\*\*+|___+)\s*$"))
        {
            outLines.Add(_theme.Hr(new string('─', Math.Min(contentWidth, 80))));
            return;
        }
        if (line.StartsWith(">", StringComparison.Ordinal))
        {
            var quoteLines = new List<string>();
            while (index < lines.Length && lines[index].StartsWith(">", StringComparison.Ordinal))
            {
                var content = lines[index].Length > 1 && lines[index][1] == ' ' ? lines[index][2..] : lines[index][1..];
                var qStyle = (string t) => _theme.Quote(_theme.Italic(t));
                var qPrefixSentinel = qStyle("\0"); var qPrefix = qPrefixSentinel[..qPrefixSentinel.IndexOf('\0')];
                quoteLines.AddRange(RenderInlineLines(content, qStyle, qPrefix));
                index++;
            }
            index--;
            while (quoteLines.Count > 0 && quoteLines[^1] == "") quoteLines.RemoveAt(quoteLines.Count - 1);
            foreach (var ql in quoteLines)
                foreach (var wrapped in AnsiWidth.WrapTextWithAnsi(ql, Math.Max(1, contentWidth - 2)))
                    outLines.Add(_theme.QuoteBorder("│ ") + wrapped);
            if (index + 1 < lines.Length && !string.IsNullOrWhiteSpace(lines[index + 1])) outLines.Add("");
            return;
        }
        if (Regex.IsMatch(line, @"^\s*([-+*]|\d{1,9}[.)])\s+"))
        {
            index = RenderList(outLines, lines, index, 0, width, contentWidth, apply, stylePrefix);
            return;
        }
        if (line.Contains('|') && index + 1 < lines.Length && Regex.IsMatch(lines[index + 1], @"^\s*\|?\s*:?-+:?\s*(\|\s*:?-+:?\s*)+\|?\s*$"))
        {
            RenderTable(outLines, lines, ref index, contentWidth, apply, stylePrefix);
            var nextIdx = index + 1;
            if (nextIdx < lines.Length && !string.IsNullOrWhiteSpace(lines[nextIdx])) outLines.Add("");
            return;
        }
        if (string.IsNullOrWhiteSpace(line))
        {
            outLines.Add("");
            return;
        }
        // paragraph: accumulate until blank or next block start
        var para = new List<string>();
        while (index < lines.Length && !string.IsNullOrWhiteSpace(lines[index]) && !IsBlockStart(lines, index))
        { para.Add(lines[index].Trim()); index++; }
        index--;
        var text = string.Join("\n", para);
        outLines.AddRange(RenderInlineLines(text, apply, stylePrefix));
        if (index + 1 < lines.Length && !lines[index + 1].StartsWith("- ", StringComparison.Ordinal) && !Regex.IsMatch(lines[index + 1], @"^\s*\d+\.\s") && !string.IsNullOrWhiteSpace(lines[index + 1]))
            outLines.Add("");
    }
    private static bool IsBlockStart(string[] lines, int index)
    {
        var line = lines[index];
        if (line.StartsWith("```", StringComparison.Ordinal)) return true;
        if (Regex.IsMatch(line, "^(#{1,6})\\s+")) return true;
        if (line.StartsWith(">", StringComparison.Ordinal)) return true;
        if (Regex.IsMatch(line, @"^\s*([-+*]|\d{1,9}[.)])\s+")) return true;
        if (Regex.IsMatch(line, @"^\s*(?:---+|\*\*\*+|___+)\s*$")) return true;
        return false;
    }
    private int RenderList(List<string> outLines, string[] lines, int index, int depth, int width, int contentWidth, Func<string, string> apply, string stylePrefix)
    {
        var indent = string.Concat(Enumerable.Repeat("    ", depth));
        var ordered = Regex.Match(lines[index], @"^\s*(\d{1,9})([.)])\s+");
        var startNumber = ordered.Success ? int.Parse(ordered.Groups[1].Value, CultureInfo.InvariantCulture) : 1;
        var itemNumber = 0;
        while (index < lines.Length && Regex.IsMatch(lines[index], @"^\s*([-+*]|\d{1,9}[.)])\s+"))
        {
            var m = Regex.Match(lines[index], @"^\s*([-+*]|\d{1,9}[.)])\s+(.*)$");
            var markerRaw = ordered.Success ? $"{startNumber + itemNumber}." : "-";
            itemNumber++;
            var rest = m.Groups[2].Value;
            var task = Regex.Match(rest, @"^\[([ xX])\]\s+(.*)$");
            string taskMarker = "";
            if (task.Success) { taskMarker = $"[{(task.Groups[1].Value is "x" or "X" ? "x" : " ")}] "; rest = task.Groups[2].Value; }
            var bullet = markerRaw + " ";
            var marker = bullet + taskMarker;
            var prefix = indent + _theme.ListBullet(marker);
            var continuation = indent + new string(' ', AnsiWidth.VisibleWidth(marker));
            var itemWidth = Math.Max(1, contentWidth - AnsiWidth.VisibleWidth(prefix));
            var renderedAny = false;
            var firstLine = true;
            while (index < lines.Length)
            {
                if (firstLine)
                {
                    var itemLines = RenderInlineLines(rest, apply, stylePrefix);
                    foreach (var il in itemLines)
                        foreach (var wrapped in AnsiWidth.WrapTextWithAnsi(il, itemWidth))
                        { outLines.Add((firstLine ? prefix : continuation) + wrapped); firstLine = false; renderedAny = true; }
                    index++;
                }
                else if (index < lines.Length && lines[index].StartsWith("  ", StringComparison.Ordinal) && !IsBlockStart(lines, index))
                {
                    var itemLines = RenderInlineLines(lines[index].Trim(), apply, stylePrefix);
                    foreach (var il in itemLines)
                        foreach (var wrapped in AnsiWidth.WrapTextWithAnsi(il, itemWidth))
                        { outLines.Add(continuation + wrapped); renderedAny = true; }
                    index++;
                }
                else break;
            }
            if (!renderedAny) outLines.Add(prefix);
        }
        if (index < lines.Length && !string.IsNullOrWhiteSpace(lines[index])) outLines.Add("");
        return index - 1;
    }
    private void RenderTable(List<string> outLines, string[] lines, ref int index, int contentWidth, Func<string, string> apply, string stylePrefix)
    {
        var header = lines[index].Trim().Trim('|').Split('|').Select(c => RenderInline(c.Trim(), apply, stylePrefix)).ToList();
        index += 2;
        var rows = new List<List<string>>();
        while (index < lines.Length && lines[index].Contains('|') && !string.IsNullOrWhiteSpace(lines[index]))
        {
            rows.Add(lines[index].Trim().Trim('|').Split('|').Select(c => RenderInline(c.Trim(), apply, stylePrefix)).ToList());
            index++;
        }
        index--;
        var numCols = header.Count;
        if (numCols == 0) return;
        var borderOverhead = 3 * numCols + 1;
        var availForCells = contentWidth - borderOverhead;
        if (availForCells < numCols)
        {
            foreach (var l in AnsiWidth.WrapTextWithAnsi(lines[index], contentWidth)) outLines.Add(l);
            return;
        }
        var natural = new int[numCols];
        var minWord = new int[numCols];
        for (var i = 0; i < numCols; i++)
        {
            natural[i] = AnsiWidth.VisibleWidth(header[i]);
            minWord[i] = Math.Max(1, Math.Min(30, header[i].Split(' ', StringSplitOptions.RemoveEmptyEntries).Select(AnsiWidth.VisibleWidth).DefaultIfEmpty(0).Max()));
        }
        foreach (var row in rows)
            for (var i = 0; i < Math.Min(row.Count, numCols); i++)
            {
                natural[i] = Math.Max(natural[i], AnsiWidth.VisibleWidth(row[i]));
                minWord[i] = Math.Max(minWord[i], Math.Max(1, Math.Min(30, row[i].Split(' ', StringSplitOptions.RemoveEmptyEntries).Select(AnsiWidth.VisibleWidth).DefaultIfEmpty(0).Max())));
            }
        var minCols = minWord.ToArray();
        var minCells = minCols.Sum();
        if (minCells > availForCells)
        {
            minCols = Enumerable.Repeat(1, numCols).ToArray();
            var remaining = availForCells - numCols;
            if (remaining > 0)
            {
                var totalWeight = minWord.Sum(w => Math.Max(0, w - 1));
                var growth = minWord.Select(w => totalWeight > 0 ? (int)Math.Floor((double)Math.Max(0, w - 1) / totalWeight * remaining) : 0).ToArray();
                for (var i = 0; i < numCols; i++) minCols[i] += growth[i];
                var leftover = remaining - growth.Sum();
                for (var i = 0; leftover > 0 && i < numCols; i++) { minCols[i]++; leftover--; }
            }
        }
        int[] colWidths;
        var totalNatural = natural.Sum() + borderOverhead;
        if (totalNatural <= contentWidth) colWidths = Enumerable.Range(0, numCols).Select(i => Math.Max(natural[i], minCols[i])).ToArray();
        else
        {
            var totalGrow = Enumerable.Range(0, numCols).Sum(i => Math.Max(0, natural[i] - minCols[i]));
            var extra = Math.Max(0, availForCells - minCols.Sum());
            colWidths = Enumerable.Range(0, numCols).Select(i =>
            {
                var delta = Math.Max(0, natural[i] - minCols[i]);
                var grow = totalGrow > 0 ? (int)Math.Floor((double)delta / totalGrow * extra) : 0;
                return minCols[i] + grow;
            }).ToArray();
            var remaining = availForCells - colWidths.Sum();
            while (remaining > 0)
            {
                var grew = false;
                for (var i = 0; i < numCols && remaining > 0; i++)
                    if (colWidths[i] < natural[i]) { colWidths[i]++; remaining--; grew = true; }
                if (!grew) break;
            }
        }
        string Separator(string left, string mid, string right) => left + "─" + string.Join($"─{mid}─", colWidths.Select(w => new string('─', w))) + "─" + right;
        outLines.Add(Separator("┌", "┬", "┐"));
        List<string[]> WrapCells(List<string> cells) => Enumerable.Range(0, numCols).Select(i => AnsiWidth.WrapTextWithAnsi(i < cells.Count ? cells[i] : "", Math.Max(1, colWidths[i])).ToArray()).ToList();
        void RenderRow(List<string[]> cellLines, bool bold)
        {
            var height = cellLines.Max(c => c.Length);
            for (var l = 0; l < height; l++)
            {
                var parts = new List<string>();
                for (var c = 0; c < numCols; c++)
                {
                    var txt = l < cellLines[c].Length ? cellLines[c][l] : "";
                    txt += new string(' ', Math.Max(0, colWidths[c] - AnsiWidth.VisibleWidth(txt)));
                    parts.Add(bold ? _theme.Bold(txt) : txt);
                }
                outLines.Add($"│ {string.Join(" │ ", parts)} │");
            }
        }
        RenderRow(WrapCells(header), true);
        var sep = Separator("├", "┼", "┤");
        outLines.Add(sep);
        for (var r = 0; r < rows.Count; r++)
        {
            RenderRow(WrapCells(rows[r]), false);
            if (r < rows.Count - 1) outLines.Add(sep);
        }
        outLines.Add(Separator("└", "┴", "┘"));
    }
    public override IReadOnlyList<string> Render(int width)
    {
        var contentWidth = Math.Max(1, width - _paddingX * 2);
        if (string.IsNullOrEmpty(_text) || string.IsNullOrWhiteSpace(_text)) return Array.Empty<string>();
        var normalized = _text.Replace("\t", "   ");
        var lines = Regex.Split(normalized, "\r\n|\r|\n");
        var apply = ApplyDefaultStyle;
        var sentinel = apply("\0");
        var idx0 = sentinel.IndexOf('\0');
        var stylePrefix = idx0 >= 0 ? sentinel[..idx0] : "";
        var contentLines = new List<string>();
        for (var i = 0; i < lines.Length; i++)
        {
            RenderBlockToken(contentLines, lines, ref i, width, contentWidth, apply, stylePrefix);
        }
        var left = new string(' ', _paddingX);
        var right = new string(' ', _paddingX);
        var outLines = new List<string>();
        var emptyLine = new string(' ', width);
        for (var i = 0; i < _paddingY; i++) outLines.Add(_bgColor is not null ? _bgColor(emptyLine) : emptyLine);
        foreach (var tokenLine in contentLines)
        {
            foreach (var wrapped in AnsiWidth.WrapTextWithAnsi(tokenLine, contentWidth))
            {
                var withMargins = left + wrapped + right;
                if (_bgColor is not null)
                {
                    var vis = AnsiWidth.VisibleWidth(withMargins);
                    outLines.Add(_bgColor(withMargins + new string(' ', Math.Max(0, width - vis))));
                }
                else
                {
                    var vis = AnsiWidth.VisibleWidth(withMargins);
                    outLines.Add(withMargins + new string(' ', Math.Max(0, width - vis)));
                }
            }
        }
        for (var i = 0; i < _paddingY; i++) outLines.Add(_bgColor is not null ? _bgColor(emptyLine) : emptyLine);
        return outLines.Count > 0 ? outLines : new[] { "" };
    }
}

public sealed class Input : ComponentBase
{
    private readonly string _prompt;
    private readonly string _placeholder;
    private readonly Func<string, string> _placeholderStyle;
    private string _value = "";
    private int _cursor;
    private int _renderedStartColumn;
    private readonly List<(string Value, int Cursor)> _undo = new();
    private readonly List<string> _killRing = new();
    private string? _lastAction;
    private string _pasteBuffer = "";
    private bool _isInPaste;
    public Action<string>? OnSubmit { get; set; }
    public Action? OnEscape { get; set; }
    public Input(string prompt = "> ", string placeholder = "", Func<string, string>? placeholderStyle = null)
    { _prompt = prompt; _placeholder = placeholder; _placeholderStyle = placeholderStyle ?? (s => s); }
    public string GetValue() => _value;
    public void SetValue(string value) { _lastAction = null; if (value != _value) PushUndo(); _value = value; _cursor = value.Length; }
    private void PushUndo() { if (_undo.Count >= 1000) _undo.RemoveAt(0); _undo.Add((_value, _cursor)); }
    private static string PrevGrapheme(string s, int cursor)
    {
        if (cursor <= 0) return "";
        var start = cursor - 1;
        var runs = AnsiWidth.Graphemes(s[..cursor]).ToList();
        return runs.Count > 0 ? runs[^1] : s[..cursor];
    }
    private void InsertCharacter(string ch)
    {
        if (char.IsWhiteSpace(ch[0]) || _lastAction != "type-word") PushUndo();
        _lastAction = "type-word";
        _value = _value[.._cursor] + ch + _value[_cursor..];
        _cursor += ch.Length;
    }
    private void HandlePaste(string pasted)
    {
        _lastAction = null; PushUndo();
        var clean = pasted.Replace("\r\n", "").Replace("\r", "").Replace("\n", "").Replace("\t", "    ");
        _value = _value[.._cursor] + clean + _value[_cursor..];
        _cursor += clean.Length;
    }
    private void DeleteWordBackwards() { if (_cursor == 0) return; var wasKill = _lastAction == "kill"; PushUndo(); var old = _cursor; MoveWordBackwards(); var from = _cursor; _cursor = old; var del = _value[from.._cursor]; PushKill(del, true, wasKill); _lastAction = "kill"; _value = _value[..from] + _value[_cursor..]; _cursor = from; }
    private void DeleteWordForwards() { if (_cursor >= _value.Length) return; var wasKill = _lastAction == "kill"; PushUndo(); var old = _cursor; MoveWordForwards(); var to = _cursor; _cursor = old; var del = _value[_cursor..to]; PushKill(del, false, wasKill); _lastAction = "kill"; _value = _value[.._cursor] + _value[to..]; }
    private void PushKill(string text, bool prepend, bool accumulate)
    {
        if (string.IsNullOrEmpty(text)) return;
        if (accumulate && _killRing.Count > 0) { var last = _killRing[^1]; _killRing[^1] = prepend ? text + last : last + text; }
        else _killRing.Add(text);
    }
    private void MoveWordBackwards() { if (_cursor == 0) return; _lastAction = null; _cursor = FindWordBackward(_value, _cursor); }
    private void MoveWordForwards() { if (_cursor >= _value.Length) return; _lastAction = null; _cursor = FindWordForward(_value, _cursor); }
    public static int FindWordBackward(string text, int cursor)
    {
        if (cursor <= 0) return 0;
        var before = text[..cursor];
        var tokens = WordTokens(before);
        var newCursor = cursor;
        while (tokens.Count > 0 && char.IsWhiteSpace(tokens[^1].Text[0])) { newCursor -= tokens[^1].Text.Length; tokens.RemoveAt(tokens.Count - 1); }
        if (tokens.Count == 0) return newCursor;
        var last = tokens[^1];
        if (last.IsWord)
        {
            var matches = Regex.Matches(last.Text, @"[(){}[\]<>.,;:'""!?+\-=*/\\|&%^$#@~`]");
            if (matches.Count == 0) newCursor -= last.Text.Length;
            else { var m = matches[^1]; newCursor -= last.Text.Length - (m.Index + m.Length); }
        }
        else
        {
            while (tokens.Count > 0 && !tokens[^1].IsWord && !char.IsWhiteSpace(tokens[^1].Text[0])) { newCursor -= tokens[^1].Text.Length; tokens.RemoveAt(tokens.Count - 1); }
        }
        return newCursor;
    }
    public static int FindWordForward(string text, int cursor)
    {
        if (cursor >= text.Length) return text.Length;
        var after = text[cursor..];
        var tokens = WordTokens(after);
        var idx = 0;
        var newCursor = cursor;
        while (idx < tokens.Count && char.IsWhiteSpace(tokens[idx].Text[0])) { newCursor += tokens[idx].Text.Length; idx++; }
        if (idx >= tokens.Count) return newCursor;
        if (tokens[idx].IsWord)
        {
            var m = Regex.Match(tokens[idx].Text, @"[(){}[\]<>.,;:'""!?+\-=*/\\|&%^$#@~`]");
            newCursor += m.Success ? m.Index : tokens[idx].Text.Length;
        }
        else
        {
            while (idx < tokens.Count && !tokens[idx].IsWord && !char.IsWhiteSpace(tokens[idx].Text[0])) { newCursor += tokens[idx].Text.Length; idx++; }
        }
        return newCursor;
    }
    private static List<(string Text, bool IsWord)> WordTokens(string text)
    {
        var list = new List<(string, bool)>();
        var i = 0;
        while (i < text.Length)
        {
            var c = text[i];
            if (char.IsWhiteSpace(c)) { var start = i; while (i < text.Length && char.IsWhiteSpace(text[i])) i++; list.Add((text[start..i], false)); }
            else if (IsAsciiWord(c)) { var start = i; while (i < text.Length && IsAsciiWord(text[i])) i++; list.Add((text[start..i], true)); }
            else if (c == '_' ) { var start = i; while (i < text.Length && (IsAsciiWord(text[i]) || text[i] == '_')) i++; list.Add((text[start..i], true)); }
            else { var start = i; i++; list.Add((text[start..i], false)); }
        }
        return list;
    }
    private static bool IsAsciiWord(char c) => char.IsLetterOrDigit(c);
    public override void HandleInput(string data)
    {
        if (data.Contains("\x1b[200~")) { _isInPaste = true; _pasteBuffer = ""; data = data.Replace("\x1b[200~", ""); }
        if (_isInPaste)
        {
            _pasteBuffer += data;
            var end = _pasteBuffer.IndexOf("\x1b[201~", StringComparison.Ordinal);
            if (end != -1)
            {
                HandlePaste(_pasteBuffer[..end]); _isInPaste = false;
                var remaining = _pasteBuffer[(end + 6)..]; _pasteBuffer = "";
                if (remaining.Length > 0) HandleInput(remaining);
            }
            return;
        }
        if (TuiKeybindings.Matches(data, "tui.select.cancel")) { OnEscape?.Invoke(); return; }
        if (TuiKeybindings.Matches(data, "tui.editor.undo")) { if (_undo.Count > 0) { var s = _undo[^1]; _undo.RemoveAt(_undo.Count - 1); _value = s.Value; _cursor = s.Cursor; _lastAction = null; } return; }
        if (TuiKeybindings.Matches(data, "tui.input.submit") || data == "\n") { OnSubmit?.Invoke(_value); return; }
        if (TuiKeybindings.Matches(data, "tui.editor.deleteCharBackward")) { _lastAction = null; if (_cursor > 0) { PushUndo(); var g = PrevGrapheme(_value, _cursor); _value = _value[..(_cursor - g.Length)] + _value[_cursor..]; _cursor -= g.Length; } return; }
        if (TuiKeybindings.Matches(data, "tui.editor.deleteCharForward")) { _lastAction = null; if (_cursor < _value.Length) { PushUndo(); var g = AnsiWidth.Graphemes(_value[_cursor..]).First(); _value = _value[.._cursor] + _value[(_cursor + g.Length)..]; } return; }
        if (TuiKeybindings.Matches(data, "tui.editor.deleteWordBackward")) { DeleteWordBackwards(); return; }
        if (TuiKeybindings.Matches(data, "tui.editor.deleteWordForward")) { DeleteWordForwards(); return; }
        if (TuiKeybindings.Matches(data, "tui.editor.deleteToLineStart")) { if (_cursor == 0) return; PushUndo(); PushKill(_value[.._cursor], true, _lastAction == "kill"); _lastAction = "kill"; _value = _value[_cursor..]; _cursor = 0; return; }
        if (TuiKeybindings.Matches(data, "tui.editor.deleteToLineEnd")) { if (_cursor >= _value.Length) return; PushUndo(); PushKill(_value[_cursor..], false, _lastAction == "kill"); _lastAction = "kill"; _value = _value[.._cursor]; return; }
        if (TuiKeybindings.Matches(data, "tui.editor.yank")) { if (_killRing.Count == 0) return; PushUndo(); var t = _killRing[^1]; _value = _value[.._cursor] + t + _value[_cursor..]; _cursor += t.Length; _lastAction = "yank"; return; }
        if (TuiKeybindings.Matches(data, "tui.editor.yankPop")) { if (_lastAction != "yank" || _killRing.Count <= 1) return; PushUndo(); var prev = _killRing[^1]; _value = _value[..(_cursor - prev.Length)] + _value[_cursor..]; _cursor -= prev.Length; var last = _killRing[^1]; _killRing.RemoveAt(_killRing.Count - 1); _killRing.Insert(0, last); var t = _killRing[^1]; _value = _value[.._cursor] + t + _value[_cursor..]; _cursor += t.Length; _lastAction = "yank"; return; }
        if (TuiKeybindings.Matches(data, "tui.editor.cursorLeft")) { _lastAction = null; if (_cursor > 0) { var g = PrevGrapheme(_value, _cursor); _cursor -= g.Length; } return; }
        if (TuiKeybindings.Matches(data, "tui.editor.cursorRight")) { _lastAction = null; if (_cursor < _value.Length) { var g = AnsiWidth.Graphemes(_value[_cursor..]).First(); _cursor += g.Length; } return; }
        if (TuiKeybindings.Matches(data, "tui.editor.cursorLineStart")) { _lastAction = null; _cursor = 0; return; }
        if (TuiKeybindings.Matches(data, "tui.editor.cursorLineEnd")) { _lastAction = null; _cursor = _value.Length; return; }
        if (TuiKeybindings.Matches(data, "tui.editor.cursorWordLeft")) { MoveWordBackwards(); return; }
        if (TuiKeybindings.Matches(data, "tui.editor.cursorWordRight")) { MoveWordForwards(); return; }
        var printable = TuiKeyParser.DecodePrintableKey(data);
        if (printable is not null) { InsertCharacter(printable); return; }
        if (data.Any(c => c < 32 || c == 0x7f || (c >= 0x80 && c <= 0x9f))) return;
        if (data.Length > 0) InsertCharacter(data);
    }
    public override IReadOnlyList<string> Render(int width)
    {
        var availableWidth = width - AnsiWidth.VisibleWidth(_prompt);
        if (availableWidth <= 0) return new[] { AnsiWidth.TruncateToWidth(_prompt, width, "") };
        if (_value.Length == 0 && !string.IsNullOrEmpty(_placeholder))
        {
            var placeholder = AnsiWidth.TruncateToWidth(_placeholder, availableWidth, "");
            var graphemes = AnsiWidth.Graphemes(placeholder).ToList();
            var atCursor = graphemes.Count > 0 ? graphemes[0] : " ";
            var afterCursor = placeholder[atCursor.Length..];
            var marker = Focused ? AnsiWidth.CursorMarker : "";
            var cursorChar = AnsiWidth.RenderFakeCursor(_placeholderStyle(atCursor));
            var textWithCursor = marker + cursorChar + _placeholderStyle(afterCursor);
            var padding = new string(' ', Math.Max(0, availableWidth - AnsiWidth.VisibleWidth(textWithCursor)));
            return new[] { _prompt + textWithCursor + padding };
        }
        var visibleText = "";
        var cursorDisplay = _cursor;
        _renderedStartColumn = 0;
        var totalWidth = AnsiWidth.VisibleWidth(_value);
        if (totalWidth < availableWidth) visibleText = _value;
        else
        {
            var scrollWidth = _cursor == _value.Length ? availableWidth - 1 : availableWidth;
            var cursorCol = AnsiWidth.VisibleWidth(_value[.._cursor]);
            if (scrollWidth > 0)
            {
                var half = scrollWidth / 2;
                int startCol;
                if (cursorCol < half) startCol = 0;
                else if (cursorCol > totalWidth - half) startCol = Math.Max(0, totalWidth - scrollWidth);
                else startCol = Math.Max(0, cursorCol - half);
                _renderedStartColumn = startCol;
                visibleText = AnsiWidth.SliceByColumn(_value, startCol, scrollWidth, true);
                var beforeCursor = AnsiWidth.SliceByColumn(_value, startCol, Math.Max(0, cursorCol - startCol), true);
                cursorDisplay = beforeCursor.Length;
            }
            else { visibleText = ""; cursorDisplay = 0; }
        }
        var afterText = visibleText[cursorDisplay..];
        var cursorGrapheme = AnsiWidth.Graphemes(afterText).FirstOrDefault();
        var before = visibleText[..cursorDisplay];
        var at = cursorGrapheme ?? " ";
        var after = at.Length <= afterText.Length ? afterText[at.Length..] : "";
        var cursorMarker = Focused ? AnsiWidth.CursorMarker : "";
        var withCursor = before + cursorMarker + AnsiWidth.RenderFakeCursor(at) + after;
        var visualLength = AnsiWidth.VisibleWidth(withCursor);
        var pad = new string(' ', Math.Max(0, availableWidth - visualLength));
        return new[] { _prompt + withCursor + pad };
    }
}

public sealed class Editor : ComponentBase
{
    private readonly ITui? _tui;
    private readonly Func<string, string> _borderColor;
    private readonly int _paddingX;
    private readonly int _autocompleteMaxVisible;
    private int _cursorLine;
    private int _cursorCol;
    private int _lastWidth = 80;
    private int _scrollOffset;
    private readonly List<string> _lines = new() { "" };
    private readonly List<(string[] Lines, int Line, int Col)> _undo = new();
    private readonly List<string> _history = new();
    private int _historyIndex = -1;
    private (string[] Lines, int Line, int Col)? _historyDraft;
    private readonly List<string> _killRing = new();
    private string? _lastAction;
    private string _pasteBuffer = "";
    private bool _isInPaste;
    private readonly Dictionary<int, string> _pastes = new();
    private int _pasteCounter;
    private int _renderedVisibleLineCount = 1;
    private int? _preferredVisualCol;
    private string? _jumpMode;
    public Action<string>? OnSubmit { get; set; }
    public Action<string>? OnChange { get; set; }
    public bool DisableSubmit { get; set; }
    public string BorderColor { get => _borderColor(""); set { } }
    public Editor(ITui? tui = null, Func<string, string>? borderColor = null, int paddingX = 0, int autocompleteMaxVisible = 5)
    {
        _tui = tui; _borderColor = borderColor ?? (s => s); _paddingX = Math.Max(0, paddingX);
        _autocompleteMaxVisible = Math.Max(3, Math.Min(20, autocompleteMaxVisible));
    }
    private int TerminalRows => _tui?.Terminal.Rows ?? 24;
    public string GetText() => string.Join("\n", _lines);
    public string[] GetLines() => _lines.ToArray();
    public (int Line, int Col) GetCursor() => (_cursorLine, _cursorCol);
    public void SetText(string text)
    {
        _lastAction = null; ExitHistoryBrowsing();
        var normalized = NormalizeText(text);
        if (GetText() != normalized) PushUndo();
        _pastes.Clear(); _pasteCounter = 0;
        SetTextInternal(normalized);
    }
    private void SetTextInternal(string text, string placement = "end")
    {
        _lines.Clear(); _lines.AddRange(text.Split('\n'));
        if (_lines.Count == 0) _lines.Add("");
        _cursorLine = placement == "start" ? 0 : _lines.Count - 1;
        _cursorCol = placement == "start" ? 0 : _lines[_cursorLine].Length;
        _scrollOffset = 0;
        OnChange?.Invoke(GetText());
    }
    public void InsertTextAtCursor(string text)
    {
        if (string.IsNullOrEmpty(text)) return;
        PushUndo(); _lastAction = null; ExitHistoryBrowsing();
        InsertTextInternal(text);
    }
    private static string NormalizeText(string text) => text.Replace("\r\n", "\n").Replace("\r", "\n").Replace("\t", "    ");
    private void InsertTextInternal(string text)
    {
        var normalized = NormalizeText(text);
        var inserted = normalized.Split('\n');
        var line = _lines[_cursorLine];
        var before = line[.._cursorCol]; var after = line[_cursorCol..];
        if (inserted.Length == 1)
        {
            _lines[_cursorLine] = before + normalized + after;
            _cursorCol += normalized.Length;
        }
        else
        {
            var newLines = new List<string>();
            newLines.AddRange(_lines.Take(_cursorLine));
            newLines.Add(before + inserted[0]);
            newLines.AddRange(inserted.Skip(1).Take(inserted.Length - 2));
            newLines.Add(inserted[^1] + after);
            newLines.AddRange(_lines.Skip(_cursorLine + 1));
            _lines.Clear(); _lines.AddRange(newLines);
            _cursorLine += inserted.Length - 1;
            _cursorCol = inserted[^1].Length;
        }
        OnChange?.Invoke(GetText());
    }
    private void PushUndo()
    {
        if (_undo.Count >= 1000) _undo.RemoveAt(0);
        _undo.Add((_lines.ToArray(), _cursorLine, _cursorCol));
    }
    private void ExitHistoryBrowsing() { _historyIndex = -1; _historyDraft = null; }
    private bool IsEmpty => _lines.Count == 1 && _lines[0] == "";
    private bool IsOnFirstVisualLine() => FindCurrentVisualLine(GetVisualLayout(_lastWidth)) == 0;
    private bool IsOnLastVisualLine() { var l = GetVisualLayout(_lastWidth); return FindCurrentVisualLine(l) == l.Rows.Count - 1; }
    public void AddToHistory(string text)
    {
        var trimmed = text.Trim(); if (trimmed.Length == 0) return;
        _history.Remove(trimmed); _history.Insert(0, trimmed);
        if (_history.Count > 100) _history.RemoveAt(_history.Count - 1);
    }
    private void NavigateHistory(int direction)
    {
        _lastAction = null;
        if (_history.Count == 0) return;
        var newIndex = _historyIndex - direction;
        if (newIndex < -1 || newIndex >= _history.Count) return;
        if (_historyIndex == -1 && newIndex >= 0) { PushUndo(); _historyDraft = (_lines.ToArray(), _cursorLine, _cursorCol); }
        _historyIndex = newIndex;
        if (_historyIndex == -1)
        {
            var draft = _historyDraft; _historyDraft = null;
            if (draft is not null) { _lines.Clear(); _lines.AddRange(draft.Value.Lines); _cursorLine = draft.Value.Line; _cursorCol = draft.Value.Col; _preferredVisualCol = null; _scrollOffset = 0; OnChange?.Invoke(GetText()); }
            else SetTextInternal("");
        }
        else SetTextInternal(_history[_historyIndex], direction == -1 ? "start" : "end");
    }
    public override void HandleInput(string data)
    {
        if (_jumpMode is not null)
        {
            if (TuiKeybindings.Matches(data, "tui.editor.jumpForward") || TuiKeybindings.Matches(data, "tui.editor.jumpBackward")) { _jumpMode = null; return; }
            var printable0 = TuiKeyParser.DecodePrintableKey(data) ?? (data.Length > 0 && data[0] >= 32 ? data[..1] : null);
            if (printable0 is not null)
            {
                var dir = _jumpMode; _jumpMode = null;
                var line = _lines[_cursorLine]; var found = dir == "forward" ? line.IndexOf(printable0[0], Math.Min(_cursorCol, line.Length)) : line.LastIndexOf(printable0[0], Math.Max(0, _cursorCol - 1));
                if (found >= 0) _cursorCol = found;
                return;
            }
            _jumpMode = null;
        }
        if (data.Contains("\x1b[200~")) { _isInPaste = true; _pasteBuffer = ""; data = data.Replace("\x1b[200~", ""); }
        if (_isInPaste)
        {
            _pasteBuffer += data;
            var end = _pasteBuffer.IndexOf("\x1b[201~", StringComparison.Ordinal);
            if (end != -1)
            {
                var content = _pasteBuffer[..end]; if (content.Length > 0) HandlePaste(content);
                _isInPaste = false; var remaining = _pasteBuffer[(end + 6)..]; _pasteBuffer = "";
                if (remaining.Length > 0) HandleInput(remaining);
            }
            return;
        }
        if (TuiKeybindings.Matches(data, "tui.input.copy")) return;
        if (TuiKeybindings.Matches(data, "tui.editor.undo")) { Undo(); return; }
        if (TuiKeybindings.Matches(data, "tui.editor.deleteToLineEnd")) { _lastAction = null; var line = _lines[_cursorLine]; if (_cursorCol < line.Length) { PushUndo(); KillPush(line[_cursorCol..], false, _lastAction == "kill"); _lastAction = "kill"; _lines[_cursorLine] = line[.._cursorCol]; OnChange?.Invoke(GetText()); } return; }
        if (TuiKeybindings.Matches(data, "tui.editor.deleteToLineStart")) { _lastAction = null; var line = _lines[_cursorLine]; if (_cursorCol > 0) { PushUndo(); KillPush(line[.._cursorCol], true, _lastAction == "kill"); _lastAction = "kill"; _lines[_cursorLine] = line[_cursorCol..]; _cursorCol = 0; OnChange?.Invoke(GetText()); } return; }
        if (TuiKeybindings.Matches(data, "tui.editor.deleteWordBackward")) { DeleteWordBackwards(); return; }
        if (TuiKeybindings.Matches(data, "tui.editor.deleteWordForward")) { DeleteWordForwards(); return; }
        if (TuiKeybindings.Matches(data, "tui.editor.deleteCharBackward")) { HandleBackspace(); return; }
        if (TuiKeybindings.Matches(data, "tui.editor.deleteCharForward")) { HandleForwardDelete(); return; }
        if (TuiKeybindings.Matches(data, "tui.editor.yank")) { Yank(); return; }
        if (TuiKeybindings.Matches(data, "tui.editor.yankPop")) { YankPop(); return; }
        if (TuiKeybindings.Matches(data, "tui.editor.historyPrevious")) { NavigateHistory(-1); return; }
        if (TuiKeybindings.Matches(data, "tui.editor.historyNext")) { NavigateHistory(1); return; }
        if (TuiKeybindings.Matches(data, "tui.editor.cursorLineStart")) { _cursorCol = 0; return; }
        if (TuiKeybindings.Matches(data, "tui.editor.cursorLineEnd")) { _cursorCol = _lines[_cursorLine].Length; return; }
        if (TuiKeybindings.Matches(data, "tui.editor.cursorWordLeft")) { MoveWordBackwards(); return; }
        if (TuiKeybindings.Matches(data, "tui.editor.cursorWordRight")) { MoveWordForwards(); return; }
        if (TuiKeybindings.Matches(data, "tui.input.newLine") || (data.Length > 1 && data[0] == 10) || data == "\x1b\r" || data == "\x1b[13;2~" || (data.Length > 1 && data.Contains('\x1b') && data.Contains('\r')) || data == "\n")
        {
            var line = _lines[_cursorLine];
            if (_cursorCol > 0 && line.Length >= _cursorCol && line[_cursorCol - 1] == '\\') { HandleBackspace(); AddNewLine(); return; }
            AddNewLine(); return;
        }
        if (TuiKeybindings.Matches(data, "tui.input.submit"))
        {
            if (DisableSubmit) return;
            var line = _lines[_cursorLine];
            if (_cursorCol > 0 && _cursorCol <= line.Length && line[_cursorCol - 1] == '\\') { HandleBackspace(); AddNewLine(); return; }
            SubmitValue(); return;
        }
        if (TuiKeybindings.Matches(data, "tui.editor.cursorUp"))
        {
            if (IsOnFirstVisualLine() && (IsEmpty || _historyIndex > -1 || _cursorCol == 0)) NavigateHistory(-1);
            else if (IsOnFirstVisualLine()) { _cursorCol = 0; }
            else MoveCursor(-1, 0);
            return;
        }
        if (TuiKeybindings.Matches(data, "tui.editor.cursorDown"))
        {
            if (_historyIndex > -1 && IsOnLastVisualLine()) NavigateHistory(1);
            else if (IsOnLastVisualLine()) _cursorCol = _lines[_cursorLine].Length;
            else MoveCursor(1, 0);
            return;
        }
        if (TuiKeybindings.Matches(data, "tui.editor.cursorRight")) { MoveCursor(0, 1); return; }
        if (TuiKeybindings.Matches(data, "tui.editor.cursorLeft")) { MoveCursor(0, -1); return; }
        if (TuiKeybindings.Matches(data, "tui.editor.pageUp")) { PageScroll(-1); return; }
        if (TuiKeybindings.Matches(data, "tui.editor.pageDown")) { PageScroll(1); return; }
        if (TuiKeybindings.Matches(data, "tui.editor.jumpForward")) { _jumpMode = "forward"; return; }
        if (TuiKeybindings.Matches(data, "tui.editor.jumpBackward")) { _jumpMode = "backward"; return; }
        if (TuiKeyParser.MatchesKey(data, "shift+space")) { InsertCharacter(" "); return; }
        var printable = TuiKeyParser.DecodePrintableKey(data);
        if (printable is not null) { InsertCharacter(printable); return; }
        if (data.Length > 0 && data[0] >= 32) InsertCharacter(data);
    }
    private void HandlePaste(string pasted)
    {
        ExitHistoryBrowsing(); _lastAction = null; PushUndo();
        var decoded = Regex.Replace(pasted, @"\x1b\[(\d+);5u", m =>
        {
            var cp = int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture);
            if (cp >= 97 && cp <= 122) return ((char)(cp - 96)).ToString();
            if (cp >= 65 && cp <= 90) return ((char)(cp - 64)).ToString();
            return m.Value;
        });
        var clean = NormalizeText(decoded);
        var filtered = new string(clean.Where(c => c == '\n' || c >= 32).ToArray());
        if (filtered.Length > 0 && (filtered[0] == '/' || filtered[0] == '~' || filtered[0] == '.'))
        {
            var line = _lines[_cursorLine];
            if (_cursorCol > 0 && char.IsLetterOrDigit(line[_cursorCol - 1])) filtered = " " + filtered;
        }
        var lines = filtered.Split('\n');
        if (lines.Length > 20)
        {
            _pasteCounter++;
            var id = _pasteCounter; _pastes[id] = filtered;
            filtered = $"[paste #{id} +{lines.Length} lines]";
        }
        InsertTextInternal(filtered);
    }
    private void PushPasteSnapshot() { PushUndo(); }
    private void InsertCharacter(string ch)
    {
        ExitHistoryBrowsing();
        if (char.IsWhiteSpace(ch[0]) || _lastAction != "type-word") PushUndo();
        _lastAction = "type-word";
        var line = _lines[_cursorLine];
        _lines[_cursorLine] = line[.._cursorCol] + ch + line[_cursorCol..];
        _cursorCol += ch.Length;
        OnChange?.Invoke(GetText());
    }
    private void AddNewLine()
    {
        PushUndo(); ExitHistoryBrowsing();
        var line = _lines[_cursorLine];
        var before = line[.._cursorCol]; var after = line[_cursorCol..];
        _lines[_cursorLine] = before;
        _lines.Insert(_cursorLine + 1, after);
        _cursorLine++; _cursorCol = 0; _lastAction = null;
        OnChange?.Invoke(GetText());
    }
    private void SubmitValue()
    {
        var text = string.Join("\n", _lines).Trim();
        _lines.Clear(); _lines.Add(""); _cursorLine = 0; _cursorCol = 0;
        _pastes.Clear(); _pasteCounter = 0;
        ExitHistoryBrowsing(); _scrollOffset = 0; _undo.Clear(); _lastAction = null;
        OnChange?.Invoke("");
        OnSubmit?.Invoke(text);
    }
    private void Undo()
    {
        if (_undo.Count == 0) return;
        var snap = _undo[^1]; _undo.RemoveAt(_undo.Count - 1);
        _lines.Clear(); _lines.AddRange(snap.Lines); _cursorLine = snap.Line; _cursorCol = snap.Col; _lastAction = null;
        OnChange?.Invoke(GetText());
    }
    private void HandleBackspace()
    {
        _lastAction = null;
        if (_cursorCol > 0)
        {
            PushUndo(); var line = _lines[_cursorLine];
            var runs = AnsiWidth.Graphemes(line[.._cursorCol]).ToList();
            var prev = runs.Count > 0 ? runs[^1] : line[.._cursorCol];
            _lines[_cursorLine] = line[..(_cursorCol - prev.Length)] + line[_cursorCol..];
            _cursorCol -= prev.Length;
        }
        else if (_cursorLine > 0)
        {
            PushUndo();
            var prevLen = _lines[_cursorLine - 1].Length;
            _lines[_cursorLine - 1] += _lines[_cursorLine];
            _lines.RemoveAt(_cursorLine); _cursorLine--; _cursorCol = prevLen;
        }
        else return;
        OnChange?.Invoke(GetText());
    }
    private void HandleForwardDelete()
    {
        _lastAction = null;
        var line = _lines[_cursorLine];
        if (_cursorCol < line.Length)
        {
            PushUndo(); var g = AnsiWidth.Graphemes(line[_cursorCol..]).First();
            _lines[_cursorLine] = line[.._cursorCol] + line[(_cursorCol + g.Length)..];
        }
        else if (_cursorLine < _lines.Count - 1)
        {
            PushUndo(); _lines[_cursorLine] += _lines[_cursorLine + 1]; _lines.RemoveAt(_cursorLine + 1);
        }
        else return;
        OnChange?.Invoke(GetText());
    }
    private void KillPush(string text, bool prepend, bool accumulate)
    {
        if (string.IsNullOrEmpty(text)) return;
        if (accumulate && _killRing.Count > 0) { var last = _killRing[^1]; _killRing[^1] = prepend ? text + last : last + text; }
        else _killRing.Add(text);
    }
    private void Yank()
    {
        if (_killRing.Count == 0) return; PushUndo(); var t = _killRing[^1];
        var line = _lines[_cursorLine];
        _lines[_cursorLine] = line[.._cursorCol] + t + line[_cursorCol..]; _cursorCol += t.Length; _lastAction = "yank"; OnChange?.Invoke(GetText());
    }
    private void YankPop()
    {
        if (_lastAction != "yank" || _killRing.Count <= 1) return; PushUndo();
        var prev = _killRing[^1]; var line = _lines[_cursorLine];
        line = line[..(_cursorCol - prev.Length)] + line[_cursorCol..]; _cursorCol -= prev.Length;
        var last = _killRing[^1]; _killRing.RemoveAt(_killRing.Count - 1); _killRing.Insert(0, last);
        var t = _killRing[^1]; _lines[_cursorLine] = line[.._cursorCol] + t + line[_cursorCol..]; _cursorCol += t.Length; _lastAction = "yank"; OnChange?.Invoke(GetText());
    }
    private void DeleteWordBackwards()
    {
        if (_cursorCol == 0) { HandleBackspace(); return; }
        var wasKill = _lastAction == "kill"; PushUndo(); var old = _cursorCol; MoveWordBackwards(); var from = _cursorCol; _cursorCol = old;
        var line = _lines[_cursorLine]; KillPush(line[from.._cursorCol], true, wasKill); _lastAction = "kill";
        _lines[_cursorLine] = line[..from] + line[_cursorCol..]; _cursorCol = from; OnChange?.Invoke(GetText());
    }
    private void DeleteWordForwards()
    {
        var line = _lines[_cursorLine];
        if (_cursorCol < line.Length)
        {
            var wasKill = _lastAction == "kill"; PushUndo(); var old = _cursorCol; MoveWordForwards(); var to = _cursorCol; _cursorCol = old;
            KillPush(line[_cursorCol..to], false, wasKill); _lastAction = "kill"; _lines[_cursorLine] = line[.._cursorCol] + line[to..]; OnChange?.Invoke(GetText());
        }
        else if (_cursorLine < _lines.Count - 1)
        {
            PushUndo(); _lines[_cursorLine] += _lines[_cursorLine + 1]; _lines.RemoveAt(_cursorLine + 1); OnChange?.Invoke(GetText());
        }
    }
    private void MoveWordBackwards() { _lastAction = null; _cursorCol = Input.FindWordBackward(_lines[_cursorLine], _cursorCol); }
    private void MoveWordForwards() { _lastAction = null; _cursorCol = Input.FindWordForward(_lines[_cursorLine], _cursorCol); }
    private VisualLayout GetVisualLayout(int width)
    {
        var rows = new List<VisualLine>();
        var firstRows = new List<int>();
        for (var li = 0; li < _lines.Count; li++)
        {
            firstRows.Add(rows.Count);
            var line = _lines[li];
            if (line.Length == 0) { rows.Add(new VisualLine { LogicalLine = li, StartCol = 0, Length = 0, Text = "" }); continue; }
            var chunks = WrapLine(line, Math.Max(1, width));
            foreach (var chunk in chunks) rows.Add(new VisualLine { LogicalLine = li, StartCol = chunk.Start, Length = chunk.Length, Text = chunk.Text });
        }
        return new VisualLayout { Rows = rows, FirstRows = firstRows, Width = width };
    }
    private sealed class VisualLine { public int LogicalLine { get; init; } public int StartCol { get; init; } public int Length { get; init; } public string Text { get; init; } = ""; }
    private sealed class VisualLayout { public List<VisualLine> Rows { get; init; } = new(); public List<int> FirstRows { get; init; } = new(); public int Width { get; init; } }
    private sealed class Chunk { public string Text { get; init; } = ""; public int Start { get; init; } public int Length { get; init; } }
    private static List<Chunk> WrapLine(string line, int maxWidth)
    {
        if (string.IsNullOrEmpty(line) || AnsiWidth.VisibleWidth(line) <= maxWidth) return new List<Chunk> { new() { Text = line, Start = 0, Length = line.Length } };
        var chunks = new List<Chunk>();
        var segs = new List<(string Text, int Index)>();
        var pos = 0;
        foreach (var g in AnsiWidth.Graphemes(line)) { segs.Add((g, pos)); pos += g.Length; }
        var currentWidth = 0; var chunkStart = 0; var wrapOpp = -1; var wrapOppWidth = 0;
        for (var i = 0; i < segs.Count; i++)
        {
            var (g, charIndex) = segs[i];
            var gw = AnsiWidth.VisibleWidth(g);
            var isWs = g.Length == 1 && char.IsWhiteSpace(g[0]);
            if (currentWidth + gw > maxWidth)
            {
                if (wrapOpp >= 0 && currentWidth - wrapOppWidth + gw <= maxWidth)
                {
                    chunks.Add(new Chunk { Text = line[chunkStart..wrapOpp], Start = chunkStart, Length = wrapOpp - chunkStart });
                    chunkStart = wrapOpp; currentWidth -= wrapOppWidth;
                }
                else if (chunkStart < charIndex)
                {
                    chunks.Add(new Chunk { Text = line[chunkStart..charIndex], Start = chunkStart, Length = charIndex - chunkStart });
                    chunkStart = charIndex; currentWidth = 0;
                }
                wrapOpp = -1;
            }
            if (gw > maxWidth)
            {
                foreach (var sub in WrapLine(g, maxWidth)) { chunks.Add(new Chunk { Text = sub.Text, Start = sub.Start + charIndex, Length = sub.Length }); }
                continue;
            }
            currentWidth += gw;
            if (i + 1 < segs.Count)
            {
                var next = segs[i + 1];
                var nextWs = next.Text.Length == 1 && char.IsWhiteSpace(next.Text[0]);
                if (isWs && !nextWs) { wrapOpp = next.Index; wrapOppWidth = currentWidth; }
            }
        }
        chunks.Add(new Chunk { Text = line[chunkStart..], Start = chunkStart, Length = line.Length - chunkStart });
        return chunks;
    }
    private int FindCurrentVisualLine(VisualLayout layout)
    {
        for (var i = 0; i < layout.Rows.Count; i++)
        {
            var r = layout.Rows[i];
            if (r.LogicalLine == _cursorLine && _cursorCol >= r.StartCol && (_cursorCol < r.StartCol + r.Length || (_cursorCol == r.StartCol + r.Length && (r.Length == 0 || i == layout.Rows.Count - 1 || layout.Rows[i + 1].LogicalLine != r.LogicalLine))))
                return i;
        }
        return Math.Max(0, layout.Rows.Count - 1);
    }
    private void MoveCursor(int lineDelta, int colDelta)
    {
        _lastAction = null;
        if (lineDelta == 0 && colDelta != 0)
        {
            if (colDelta < 0) { if (_cursorCol > 0) { var g = AnsiWidth.Graphemes(_lines[_cursorLine][.._cursorCol]).Last(); _cursorCol -= g.Length; } else if (_cursorLine > 0) { _cursorLine--; _cursorCol = _lines[_cursorLine].Length; } }
            else { if (_cursorCol < _lines[_cursorLine].Length) _cursorCol += AnsiWidth.Graphemes(_lines[_cursorLine][_cursorCol..]).First().Length; else if (_cursorLine < _lines.Count - 1) { _cursorLine++; _cursorCol = 0; } }
            _preferredVisualCol = null; return;
        }
        var layout = GetVisualLayout(_lastWidth);
        var currentRow = FindCurrentVisualLine(layout);
        var targetRow = Math.Clamp(currentRow + lineDelta, 0, layout.Rows.Count - 1);
        var currentVisual = layout.Rows[currentRow];
        var col = _preferredVisualCol ?? AnsiWidth.VisibleWidth(_lines[_cursorLine][.._cursorCol]);
        _preferredVisualCol = col;
        var row = layout.Rows[targetRow];
        _cursorLine = row.LogicalLine;
        var text = _lines[_cursorLine];
        var chunk = text.Substring(row.StartCol, Math.Min(row.Length, text.Length - row.StartCol));
        var acc = 0; var idx = 0;
        var segs = AnsiWidth.Graphemes(chunk).ToList();
        while (idx < segs.Count)
        {
            var w = AnsiWidth.VisibleWidth(segs[idx]);
            if (acc + w > col) break;
            acc += w; idx++;
        }
        _cursorCol = row.StartCol + segs.Take(Math.Min(idx, segs.Count)).Sum(s => s.Length);
    }
    private void PageScroll(int direction)
    {
        var maxVisible = Math.Max(5, (int)Math.Floor(TerminalRows * 0.3));
        _scrollOffset = Math.Max(0, _scrollOffset + direction * maxVisible);
    }
    private static string CreateScrollBorder(string direction, int hiddenLineCount, int width)
    {
        var label = $" {direction} {hiddenLineCount} more ";
        var labelWidth = AnsiWidth.VisibleWidth(label);
        if (labelWidth + 2 <= width)
        {
            var left = (width - labelWidth) / 2;
            return new string('─', left) + label + new string('─', width - left - labelWidth);
        }
        var indicator = $"─── {direction} {hiddenLineCount} more ";
        var remaining = width - AnsiWidth.VisibleWidth(indicator);
        if (remaining >= 0) return indicator + new string('─', remaining);
        var ellipsis = "...".Substring(0, Math.Min(3, Math.Max(0, width)));
        return AnsiWidth.SliceByColumn(indicator, 0, Math.Max(0, width - ellipsis.Length), true) + ellipsis;
    }
    public override IReadOnlyList<string> Render(int width)
    {
        var maxPadding = Math.Max(0, (width - 1) / 2);
        var paddingX = Math.Min(_paddingX, maxPadding);
        var contentWidth = Math.Max(1, width - paddingX * 2);
        var layoutWidth = Math.Max(1, contentWidth - (paddingX > 0 ? 0 : 1));
        _lastWidth = layoutWidth;
        var layout = GetVisualLayout(layoutWidth);
        var rowCount = layout.Rows.Count;
        var maxVisibleLines = Math.Max(5, (int)Math.Floor(TerminalRows * 0.3));
        var cursorRow = FindCurrentVisualLine(layout);
        if (cursorRow < _scrollOffset) _scrollOffset = cursorRow;
        else if (cursorRow >= _scrollOffset + maxVisibleLines) _scrollOffset = cursorRow - maxVisibleLines + 1;
        var maxScroll = Math.Max(0, rowCount - maxVisibleLines);
        _scrollOffset = Math.Max(0, Math.Min(_scrollOffset, maxScroll));
        var visible = new List<(string Text, bool HasCursor, int CursorPos)>();
        for (var i = _scrollOffset; i < Math.Min(_scrollOffset + maxVisibleLines, rowCount); i++)
        {
            var row = layout.Rows[i];
            if (i != cursorRow) { visible.Add((row.Text, false, 0)); continue; }
            var cp = Math.Max(0, Math.Min(_cursorCol - row.StartCol, row.Text.Length));
            visible.Add((row.Text, true, cp));
        }
        _renderedVisibleLineCount = visible.Count;
        var result = new List<string>();
        var left = new string(' ', paddingX); var right = left;
        result.Add(_borderColor(_scrollOffset > 0 ? CreateScrollBorder("↑", _scrollOffset, width) : new string('─', width)));
        foreach (var (text, hasCursor, cursorPos) in visible)
        {
            var display = text;
            var lineWidth = AnsiWidth.VisibleWidth(text);
            var cursorInPadding = false;
            if (hasCursor)
            {
                var before = display[..cursorPos]; var after = display[cursorPos..];
                var marker = Focused ? AnsiWidth.CursorMarker : "";
                if (after.Length > 0)
                {
                    var first = AnsiWidth.Graphemes(after).First();
                    display = before + marker + AnsiWidth.RenderFakeCursor(first) + after[first.Length..];
                }
                else
                {
                    display = before + marker + AnsiWidth.RenderFakeCursor(" ");
                    lineWidth++;
                    if (lineWidth > contentWidth && paddingX > 0) cursorInPadding = true;
                }
            }
            var pad = new string(' ', Math.Max(0, contentWidth - lineWidth));
            var lineRight = cursorInPadding ? right[1..] : right;
            result.Add(left + display + pad + lineRight);
        }
        var below = rowCount - (_scrollOffset + visible.Count);
        result.Add(_borderColor(below > 0 ? CreateScrollBorder("↓", below, width) : new string('─', width)));
        return result;
    }
}
