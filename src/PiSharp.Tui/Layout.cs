using System.Text;

namespace PiSharp.Tui;

public sealed class LayoutViewport
{
    public int Width { get; init; }
    public int Height { get; init; }
}

public sealed class StackEntryOptions
{
    public int? Basis { get; init; }
    public bool BasisAuto { get; init; }
    public int? Grow { get; init; }
    public int? Shrink { get; init; }
    public int? MinSize { get; init; }
    public int? MaxSize { get; init; }
    public Func<LayoutViewport, bool>? Visible { get; init; }
}

public sealed class StackEntry
{
    public IComponent Component { get; init; } = null!;
    public int? Basis { get; init; }
    public bool BasisAuto { get; init; }
    public int Grow { get; init; }
    public int Shrink { get; init; } = 1;
    public int MinSize { get; init; }
    public int MaxSize { get; init; } = int.MaxValue;
    public Func<LayoutViewport, bool>? Visible { get; init; }
}

public interface ILayoutNodeProvider
{
    ILayoutNode? GetLayoutNode();
}

public abstract class ILayoutNode { }

public sealed class StackLayoutNode : ILayoutNode
{
    public required string Type { get; init; }
    public required IReadOnlyList<StackEntry> Entries { get; init; }
    public int Gap { get; init; }
    public string Align { get; init; } = "stretch";
}

public sealed class ScrollLayoutNode : ILayoutNode
{
    public required IComponent Component { get; init; }
    public required ScrollView State { get; init; }
}

public sealed class LayoutRect
{
    public int X { get; set; }
    public int Y { get; set; }
    public int Width { get; set; }
    public int Height { get; set; }
    public LayoutRect Clone() => new() { X = X, Y = Y, Width = Width, Height = Height };
}

public sealed class LayoutBox
{
    public required IComponent Component { get; init; }
    public LayoutRect Rect { get; set; } = new();
    public LayoutRect Clip { get; set; } = new();
    public List<LayoutBox> Children { get; } = new();
    public LayoutBox? Parent { get; set; }
    public IReadOnlyList<string>? Lines { get; set; }
    public int LineOffset { get; set; }
    public ScrollView? ScrollView { get; set; }
    public IReadOnlyList<string>? ScrollContentLines { get; set; }
    public int Layer { get; set; }
}

public sealed class LayoutFrame
{
    public required LayoutBox Root { get; init; }
    public int Width { get; init; }
    public int Height { get; init; }
    public required List<string> Lines { get; init; }
    public ScrollView? PrimaryScrollView { get; init; }
}

public sealed class ScrollbarGeometry
{
    public int Column { get; init; }
    public int TrackTop { get; init; }
    public int TrackHeight { get; init; }
    public int ThumbTop { get; init; }
    public int ThumbHeight { get; init; }
    public int MaxScrollTop { get; init; }
}

public static class TuiLayout
{
    private sealed class LayoutContext
    {
        public LayoutViewport Viewport = new();
        public ScrollView? PrimaryScrollView;
        public Action? RequestRender;
    }

    private static LayoutRect Intersect(LayoutRect a, LayoutRect b)
    {
        var x = Math.Max(a.X, b.X);
        var y = Math.Max(a.Y, b.Y);
        var right = Math.Min(a.X + a.Width, b.X + b.Width);
        var bottom = Math.Min(a.Y + a.Height, b.Y + b.Height);
        return new LayoutRect { X = x, Y = y, Width = Math.Max(0, right - x), Height = Math.Max(0, bottom - y) };
    }

    private static LayoutBox LayoutComponent(LayoutContext context, IComponent component, int x, int y, int width, int? height, LayoutRect clip)
    {
        var safeWidth = Math.Max(1, width);
        var node = (component as ILayoutNodeProvider)?.GetLayoutNode();
        if (node is null)
        {
            var lines = component.Render(safeWidth);
            var allocatedHeight = height is null ? lines.Count : Math.Max(0, height.Value);
            var lineOffset = 0;
            if (lines.Count > allocatedHeight && allocatedHeight > 0)
            {
                var cursorLine = -1;
                for (var i = 0; i < lines.Count; i++) if (lines[i].Contains(AnsiWidth.CursorMarker, StringComparison.Ordinal)) { cursorLine = i; break; }
                if (cursorLine >= allocatedHeight) lineOffset = cursorLine - allocatedHeight + 1;
            }
            var rect = new LayoutRect { X = x, Y = y, Width = safeWidth, Height = allocatedHeight };
            return new LayoutBox
            {
                Component = component, Rect = rect, Clip = Intersect(clip, rect), Lines = lines, LineOffset = lineOffset,
            };
        }
        if (node is ScrollLayoutNode scroll)
        {
            var previousScrollTop = scroll.State.ScrollTop;
            var contentWidth = scroll.State.GetContentWidth(safeWidth);
            var childBox = LayoutComponent(context, scroll.Component, x, y - previousScrollTop, contentWidth, null, clip);
            var contentHeight = childBox.Rect.Height;
            var viewportHeight = height is null ? contentHeight : Math.Max(0, height.Value);
            scroll.State.UpdateLayout(contentHeight, viewportHeight, context.RequestRender ?? (() => { }));
            var delta = previousScrollTop - scroll.State.ScrollTop;
            TranslateBox(childBox, delta);
            if (scroll.State.Primary || context.PrimaryScrollView is null) context.PrimaryScrollView = scroll.State;
            var rect = new LayoutRect { X = x, Y = y, Width = safeWidth, Height = viewportHeight };
            var childClip = Intersect(clip, rect);
            var box = new LayoutBox
            {
                Component = component, Rect = rect, Clip = childClip, ScrollView = scroll.State,
                ScrollContentLines = scroll.Component.Render(contentWidth),
            };
            box.Children.Add(childBox);
            childBox.Parent = box;
            UpdateClips(childBox, childClip);
            return box;
        }
        if (node is StackLayoutNode stack)
        {
            var viewport = context.Viewport;
            var entries = stack.Entries.Where(e => e.Visible?.Invoke(viewport) ?? true).ToList();
            var gap = Math.Max(0, stack.Gap);
            var gapTotal = Math.Max(0, entries.Count - 1) * gap;
            if (stack.Type == "vstack")
            {
                var intrinsicHeights = entries.Select(e => e.Basis ?? e.Component.Render(safeWidth).Count).ToList();
                var sizes = AllocateStackSizes(entries, intrinsicHeights, height, gap);
                var naturalHeight = sizes.Sum() + gapTotal;
                var allocatedHeight = height is null ? naturalHeight : Math.Max(0, height.Value);
                var rect = new LayoutRect { X = x, Y = y, Width = safeWidth, Height = allocatedHeight };
                var box = new LayoutBox { Component = component, Rect = rect, Clip = Intersect(clip, rect) };
                var childY = y;
                for (var index = 0; index < entries.Count; index++)
                {
                    var child = LayoutComponent(context, entries[index].Component, x, childY, safeWidth, sizes[index], box.Clip);
                    child.Parent = box;
                    box.Children.Add(child);
                    childY += sizes[index] + gap;
                }
                return box;
            }
            else
            {
                var intrinsicWidths = new List<int>();
                foreach (var e in entries)
                {
                    if (e.Basis is int b) intrinsicWidths.Add(b);
                    else
                    {
                        var lines = e.Component.Render(safeWidth);
                        intrinsicWidths.Add(lines.Count == 0 ? 0 : lines.Max(l => AnsiWidth.VisibleWidth(l)));
                    }
                }
                var widths = AllocateStackSizes(entries, intrinsicWidths, safeWidth, gap);
                var intrinsicHeights = new List<int>();
                for (var i = 0; i < entries.Count; i++) intrinsicHeights.Add(entries[i].Component.Render(Math.Max(1, widths[i])).Count);
                var allocatedHeight = height is null ? (intrinsicHeights.Count == 0 ? 0 : intrinsicHeights.Max()) : Math.Max(0, height.Value);
                var rect = new LayoutRect { X = x, Y = y, Width = safeWidth, Height = allocatedHeight };
                var box = new LayoutBox { Component = component, Rect = rect, Clip = Intersect(clip, rect) };
                var childX = x;
                for (var index = 0; index < entries.Count; index++)
                {
                    var naturalChildHeight = intrinsicHeights[index];
                    var childHeight = stack.Align == "stretch" ? allocatedHeight : Math.Min(allocatedHeight, naturalChildHeight);
                    var childY = y;
                    if (stack.Align == "center") childY += (allocatedHeight - childHeight) / 2;
                    else if (stack.Align == "end") childY += allocatedHeight - childHeight;
                    var childWidth = widths[index];
                    if (childWidth == 0)
                    {
                        var emptyBox = new LayoutBox
                        {
                            Component = entries[index].Component,
                            Rect = new LayoutRect { X = childX, Y = childY, Width = 0, Height = childHeight },
                            Clip = new LayoutRect { X = childX, Y = childY, Width = 0, Height = 0 },
                        };
                        emptyBox.Parent = box;
                        box.Children.Add(emptyBox);
                    }
                    else
                    {
                        var child = LayoutComponent(context, entries[index].Component, childX, childY, childWidth, childHeight, box.Clip);
                        child.Parent = box;
                        box.Children.Add(child);
                    }
                    childX += childWidth + gap;
                }
                return box;
            }
        }
        throw new InvalidOperationException("unknown layout node");
    }

    private static void TranslateBox(LayoutBox box, int deltaY)
    {
        box.Rect.Y += deltaY;
        foreach (var child in box.Children) TranslateBox(child, deltaY);
    }

    private static void UpdateClips(LayoutBox box, LayoutRect parentClip)
    {
        box.Clip = Intersect(parentClip, box.Rect);
        foreach (var child in box.Children) UpdateClips(child, box.Clip);
    }

    public static List<int> AllocateStackSizes(IReadOnlyList<StackEntry> entries, IReadOnlyList<int> intrinsicSizes, int? availableSize, int gap)
    {
        var sizes = new int[entries.Count];
        for (var i = 0; i < entries.Count; i++)
        {
            var e = entries[i];
            var raw = e.Basis ?? (intrinsicSizes.Count > i ? intrinsicSizes[i] : 0);
            sizes[i] = ClampSize(raw, e);
        }
        if (availableSize is null) return sizes.ToList();
        var contentSize = Math.Max(0, availableSize.Value - Math.Max(0, entries.Count - 1) * gap);
        var total = sizes.Sum();
        if (total < contentSize) Distribute(sizes, entries, contentSize - total, "grow");
        else if (total > contentSize) Distribute(sizes, entries, total - contentSize, "shrink");
        return sizes.ToList();
    }

    private static int ClampSize(int size, StackEntry entry)
    {
        var min = Math.Max(0, entry.MinSize);
        var max = Math.Max(min, entry.MaxSize);
        return Math.Max(min, Math.Min(max, Math.Max(0, size)));
    }

    private static void Distribute(int[] sizes, IReadOnlyList<StackEntry> entries, int amount, string mode)
    {
        var remaining = amount;
        while (remaining > 0)
        {
            var candidates = new List<(StackEntry Entry, int Index)>();
            for (var index = 0; index < entries.Count; index++)
            {
                var entry = entries[index];
                if (mode == "grow")
                {
                    if (entry.Grow > 0 && sizes[index] < entry.MaxSize) candidates.Add((entry, index));
                }
                else
                {
                    if (entry.Shrink > 0 && sizes[index] > entry.MinSize) candidates.Add((entry, index));
                }
            }
            if (candidates.Count == 0) return;
            long totalWeight = 0;
            foreach (var (entry, index) in candidates)
                totalWeight += mode == "grow" ? entry.Grow : (long)entry.Shrink * Math.Max(1, sizes[index]);
            if (totalWeight <= 0) return;
            var distributed = 0;
            foreach (var (entry, index) in candidates)
            {
                if (remaining <= 0) break;
                long weight = mode == "grow" ? entry.Grow : (long)entry.Shrink * Math.Max(1, sizes[index]);
                var proposed = Math.Max(1, (int)Math.Floor((remaining * (double)weight) / totalWeight));
                var capacity = mode == "grow" ? entry.MaxSize - sizes[index] : sizes[index] - entry.MinSize;
                var delta = Math.Min(remaining, Math.Min(proposed, capacity));
                if (delta <= 0) continue;
                sizes[index] += mode == "grow" ? delta : -delta;
                remaining -= delta;
                distributed += delta;
            }
            if (distributed == 0) return;
        }
    }

    public static LayoutFrame RenderLayoutFrame(IComponent root, int width, int height, Action requestRender)
    {
        var safeWidth = Math.Max(1, width);
        var safeHeight = Math.Max(1, height);
        var context = new LayoutContext { Viewport = new LayoutViewport { Width = safeWidth, Height = safeHeight }, RequestRender = requestRender };
        var rootBox = LayoutComponent(context, root, 0, 0, safeWidth, safeHeight, new LayoutRect { X = 0, Y = 0, Width = safeWidth, Height = safeHeight });
        var lines = Enumerable.Repeat("", safeHeight).ToList();
        PaintBox(rootBox, lines, safeWidth);
        return new LayoutFrame { Root = rootBox, Width = safeWidth, Height = safeHeight, Lines = lines, PrimaryScrollView = context.PrimaryScrollView };
    }

    private static string ReplaceScrollbarCell(string line, int column, int totalWidth, string replacement, bool preserveTargetBackground)
    {
        if (AnsiWidth.IsImageLine(line)) return line;
        var start = column;
        var end = column + 1;
        // map to grapheme range
        var currentCol = 0;
        var i = 0;
        while (i < line.Length)
        {
            var ansi = AnsiWidth.ExtractAnsiCode(line, i);
            if (ansi is not null) { i += ansi.Length; continue; }
            var textEnd = i;
            while (textEnd < line.Length && AnsiWidth.ExtractAnsiCode(line, textEnd) is null) textEnd++;
            foreach (var seg in AnsiWidth.Graphemes(line.Substring(i, textEnd - i)))
            {
                var w = AnsiWidth.GraphemeWidth(seg);
                if (w > 0 && column >= currentCol && column < currentCol + w) { start = currentCol; end = currentCol + w; goto found; }
                currentCol += w;
            }
            i = textEnd;
        }
    found:
        var before = AnsiWidth.SliceByColumn(line, 0, start, true);
        var target = AnsiWidth.SliceByColumn(line, start, end - start, true);
        var after = AnsiWidth.SliceByColumn(line, end, Math.Max(0, totalWidth - end), true);
        var targetPrefix = new StringBuilder();
        var targetIndex = 0;
        while (targetIndex < target.Length)
        {
            var ansi = AnsiWidth.ExtractAnsiCode(target, targetIndex);
            if (ansi is null) break;
            targetPrefix.Append(ansi.Code);
            targetIndex += ansi.Length;
        }
        var beforePadding = new string(' ', Math.Max(0, start - AnsiWidth.VisibleWidth(before)));
        var cellPaddingBefore = new string(' ', Math.Max(0, column - start));
        var cellPaddingAfter = new string(' ', Math.Max(0, end - column - 1));
        var targetStyle = "\x1b[0m\x1b]8;;\x07" + (preserveTargetBackground ? AnsiWidth.GetActiveBackgroundAnsi(targetPrefix.ToString()) : "");
        return before + beforePadding + targetStyle + cellPaddingBefore + replacement + cellPaddingAfter + after;
    }

    public static ScrollbarGeometry? GetScrollbarGeometry(LayoutBox box, bool includeHiddenAuto = false)
    {
        if (box.ScrollView is null || box.Rect.Width <= 0 || box.Rect.Height <= 0) return null;
        var contentHeight = box.Children.Count > 0 ? box.Children[0].Rect.Height : (box.ScrollContentLines?.Count ?? 0);
        var trackHeight = box.Rect.Height;
        var canRevealHiddenAuto = includeHiddenAuto && box.ScrollView.Scrollbar == "auto" && contentHeight > trackHeight;
        if (!box.ScrollView.IsScrollbarVisible && !canRevealHiddenAuto) return null;
        var minThumbHeight = Math.Min(2, trackHeight);
        var thumbHeight = Math.Max(minThumbHeight, Math.Min(trackHeight, (int)Math.Round((double)trackHeight * trackHeight / contentHeight)));
        var maxScrollTop = Math.Max(0, contentHeight - trackHeight);
        var maxThumbTop = trackHeight - thumbHeight;
        var thumbOffset = maxScrollTop == 0 ? 0 : (int)Math.Round((double)box.ScrollView.ScrollTop / maxScrollTop * maxThumbTop);
        var column = box.Rect.X + box.Rect.Width - 1;
        if (column < box.Clip.X || column >= box.Clip.X + box.Clip.Width) return null;
        return new ScrollbarGeometry
        {
            Column = column, TrackTop = box.Rect.Y, TrackHeight = trackHeight, ThumbTop = box.Rect.Y + thumbOffset,
            ThumbHeight = thumbHeight, MaxScrollTop = maxScrollTop,
        };
    }

    private static void PaintScrollbar(LayoutBox box, List<string> screen, int totalWidth)
    {
        var geometry = GetScrollbarGeometry(box);
        if (geometry is null || box.ScrollView is null) return;
        for (var offset = 0; offset < geometry.TrackHeight; offset++)
        {
            var row = geometry.TrackTop + offset;
            if (row < box.Clip.Y || row >= box.Clip.Y + box.Clip.Height || row < 0 || row >= screen.Count) continue;
            var isThumb = row >= geometry.ThumbTop && row < geometry.ThumbTop + geometry.ThumbHeight;
            var replacement = isThumb
                ? box.ScrollView.ScrollbarThumbStyle(box.ScrollView.IsScrollbarActive ? "█" : "┃")
                : box.ScrollView.ScrollbarTrackStyle("│");
            screen[row] = ReplaceScrollbarCell(screen[row] ?? "", geometry.Column, totalWidth, replacement, box.ScrollView.Scrollbar != "always");
        }
    }

    private static void PaintBox(LayoutBox box, List<string> screen, int totalWidth)
    {
        if (box.Lines is not null)
        {
            var offset = box.LineOffset;
            var firstRow = Math.Max(box.Rect.Y, Math.Max(box.Clip.Y, 0));
            var lastRow = Math.Min(box.Rect.Y + box.Rect.Height, Math.Min(box.Clip.Y + box.Clip.Height, screen.Count));
            for (var row = firstRow; row < lastRow; row++)
            {
                var sourceIndex = offset + row - box.Rect.Y;
                if (sourceIndex < 0 || sourceIndex >= box.Lines.Count) continue;
                var line = box.Lines[sourceIndex];
                if (line.StartsWith("\x1b]133;", StringComparison.Ordinal))
                {
                    var idx = 0;
                    while (idx < line.Length && line[idx] == '\x1b')
                    {
                        var m = System.Text.RegularExpressions.Regex.Match(line[idx..], @"^\x1b\]133;[ABC](?:\x07|\x1b\\)");
                        if (!m.Success) break;
                        idx += m.Length;
                    }
                    line = line[idx..];
                }
                if (box.Rect.X == 0 && box.Rect.Width >= totalWidth && (AnsiWidth.IsImageLine(line) || string.IsNullOrEmpty(screen[row])))
                {
                    screen[row] = line;
                }
                else
                {
                    screen[row] = AnsiWidth.CompositeTuiLine(screen[row] ?? "", line, box.Rect.X, box.Rect.Width, totalWidth);
                }
            }
        }
        foreach (var child in box.Children) PaintBox(child, screen, totalWidth);
        if (box.ScrollView is not null && box.ScrollContentLines is not null && box.ScrollView.ScrollTop > 0 && box.Rect.Height > 0)
        {
            var scrollTop = box.ScrollView.ScrollTop;
            var minRow = Math.Max(0, scrollTop - 100);
            for (var imageRow = scrollTop - 1; imageRow >= minRow; imageRow--)
            {
                var imageLine = imageRow < box.ScrollContentLines.Count ? box.ScrollContentLines[imageRow] : "";
                if (!AnsiWidth.IsImageLine(imageLine)) continue;
                break;
            }
        }
        PaintScrollbar(box, screen, totalWidth);
    }

    public static List<LayoutBox> GetLayoutBoxesAt(LayoutFrame frame, int x, int y)
    {
        var result = new List<(LayoutBox Box, int Depth)>();
        void Visit(LayoutBox box, int depth)
        {
            if (x < box.Clip.X || x >= box.Clip.X + box.Clip.Width || y < box.Clip.Y || y >= box.Clip.Y + box.Clip.Height) return;
            result.Add((box, depth));
            foreach (var child in box.Children) Visit(child, depth + 1);
        }
        Visit(frame.Root, 0);
        return result.OrderByDescending(r => r.Box.Layer).ThenByDescending(r => r.Depth).Select(r => r.Box).ToList();
    }

    public static LayoutBox? GetScrollViewBox(LayoutFrame frame, ScrollView scrollView)
    {
        LayoutBox? Visit(LayoutBox box)
        {
            if (ReferenceEquals(box.ScrollView, scrollView)) return box;
            foreach (var child in box.Children) { var match = Visit(child); if (match is not null) return match; }
            return null;
        }
        return Visit(frame.Root);
    }

    public static List<ScrollView> GetScrollViewsAt(LayoutFrame frame, int x, int y)
    {
        var result = new List<(ScrollView View, int Depth)>();
        void Visit(LayoutBox box, int depth)
        {
            if (x < box.Clip.X || x >= box.Clip.X + box.Clip.Width || y < box.Clip.Y || y >= box.Clip.Y + box.Clip.Height) return;
            if (box.ScrollView is not null && x >= box.Rect.X && x < box.Rect.X + box.Rect.Width && y >= box.Rect.Y && y < box.Rect.Y + box.Rect.Height)
                result.Add((box.ScrollView, depth));
            foreach (var child in box.Children) Visit(child, depth + 1);
        }
        Visit(frame.Root, 0);
        return result.OrderByDescending(r => r.Depth).Select(r => r.View).ToList();
    }
}
