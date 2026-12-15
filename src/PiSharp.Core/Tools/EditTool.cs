using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using PiSharp.Core.Json;
using PiSharp.Core.Paths;
using PiSharp.Core.Util;

namespace PiSharp.Core.Tools;

public sealed class EditTool : ITool
{
    public string Name => "edit";
    public JsonObject Declaration => ToolSchemas.Edit;
    public string? PromptSnippet => "Make precise file edits with exact text replacement, including multiple disjoint edits in one call";
    public IReadOnlyList<string> PromptGuidelines =>
    [
        "Use edit for targeted changes. Batch changes to one file in a single call.",
        "Each edits[].oldText must exactly and uniquely match the original file. Keep matches short and non-overlapping; merge nearby changes without including large unchanged regions.",
    ];

    public static JsonObject PrepareArguments(JsonObject input)
    {
        var args = input;
        if (args["edits"] is JsonValue ev && ev.TryGetValue<string>(out var editsText))
        {
            try
            {
                var parsed = PiJson.Parse(editsText);
                if (parsed is JsonArray) args["edits"] = parsed;
                else if (parsed is JsonObject po && PiJson.Str(po, "oldText") is not null && PiJson.Str(po, "newText") is not null)
                    args["edits"] = new JsonArray(po);
            }
            catch { }
        }
        else if (PiJson.Obj(args, "edits") is { } single && PiJson.Str(single, "oldText") is not null && PiJson.Str(single, "newText") is not null)
        {
            var singleCopy = (JsonObject)single.DeepClone();
            args["edits"] = new JsonArray(singleCopy);
        }
        if (PiJson.Str(args, "oldText") is { } oldText && PiJson.Str(args, "newText") is { } newText)
        {
            var edits = PiJson.Arr(args, "edits") is { } existing ? (JsonArray)existing.DeepClone() : new JsonArray();
            edits.Add(new JsonObject { ["oldText"] = oldText, ["newText"] = newText });
            var result = (JsonObject)args.DeepClone();
            result.Remove("oldText");
            result.Remove("newText");
            result["edits"] = edits;
            return result;
        }
        return args;
    }

    public async Task<ToolResult> ExecuteAsync(string toolCallId, JsonObject args, ToolContext ctx, Func<JsonObject, Task>? onUpdate, CancellationToken ct)
    {
        args = PrepareArguments(args);
        ValidateInput(args, out var edits);
        var path = PiJson.Str(args, "path")!;
        var candidates = PathCandidates.ReadCandidates(path, ctx.Cwd);
        return await MutationQueue.LockAsync(candidates.Select(c => c.AbsolutePath), async () =>
        {
            if (ct.IsCancellationRequested) throw new ToolException("Operation aborted");
            var lookup = PathCandidates.FindExisting(candidates, p =>
            {
                try
                {
                    if (!File.Exists(p)) return false;
                    using var _ = File.Open(p, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite);
                    return true;
                }
                catch (FileNotFoundException) { return false; }
                catch (DirectoryNotFoundException) { return false; }
                catch (UnauthorizedAccessException) { return false; }
            }, ct);
            if (lookup.Error is not null || lookup.Candidate is null)
            {
                var shown = lookup.Candidate?.Spelling ?? path;
                throw new ToolException($"Could not edit file: {shown}. Error code: ENOENT.");
            }
            var shownPath = lookup.Candidate.Spelling;
            var absolutePath = lookup.Candidate.AbsolutePath;
            if (!File.Exists(absolutePath))
                throw new ToolException($"Could not edit file: {shownPath}. Error code: ENOENT.");
            var rawBytes = await File.ReadAllBytesAsync(absolutePath, ct);
            var rawContent = Encoding.UTF8.GetString(rawBytes);
            if (ct.IsCancellationRequested) throw new ToolException("Operation aborted");
            var bom = rawContent.Length > 0 && rawContent[0] == '\uFEFF' ? "\uFEFF" : "";
            var content = bom.Length > 0 ? rawContent[1..] : rawContent;
            var normalized = NormalizeToLf(content);
            var applied = ApplyEditsToNormalizedContent(normalized, edits, shownPath);
            var diff = GenerateEditDiff(shownPath, applied.BaseContent, applied.NewContent, applied.Replacements);
            if (ct.IsCancellationRequested) throw new ToolException("Operation aborted");
            var finalContent = bom + (content == normalized ? applied.NewContent : ApplyReplacementsToOriginal(content, applied.Replacements));
            await File.WriteAllTextAsync(absolutePath, finalContent, new UTF8Encoding(false), ct);
            if (ct.IsCancellationRequested) throw new ToolException("Operation aborted");
            var details = new JsonObject { ["diff"] = diff.Diff, ["patch"] = diff.Patch };
            if (diff.FirstChangedLine is not null) details["firstChangedLine"] = diff.FirstChangedLine.Value;
            return new ToolResult
            {
                Content = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = $"Successfully replaced {edits.Count} block(s) in {shownPath}." }),
                Details = details,
            };
        });
    }

    private static void ValidateInput(JsonObject input, out List<(string OldText, string NewText)> edits)
    {
        edits = [];
        if (PiJson.Arr(input, "edits") is not { Count: > 0 } arr)
            throw new ToolException("Edit tool input is invalid. edits must contain at least one replacement.");
        foreach (var node in arr)
        {
            if (node is not JsonObject e || PiJson.Str(e, "oldText") is not { } oldText || PiJson.Str(e, "newText") is not { } newText)
                throw new ToolException("Edit tool input is invalid. edits must contain at least one replacement.");
            edits.Add((oldText, newText));
        }
    }

    public static string NormalizeToLf(string text) => text.Replace("\r\n", "\n").Replace('\r', '\n');

    public static string NormalizeForFuzzyMatch(string text)
    {
        var normalized = text.Normalize(NormalizationForm.FormKC);
        var lines = normalized.Split('\n').Select(l => l.TrimEnd()).ToArray();
        var joined = string.Join("\n", lines);
        joined = Regex.Replace(joined, "[\u2018\u2019\u201A\u201B]", "'");
        joined = Regex.Replace(joined, "[\u201C\u201D\u201E\u201F]", "\"");
        joined = Regex.Replace(joined, "[\u2010\u2011\u2012\u2013\u2014\u2015\u2212]", "-");
        joined = Regex.Replace(joined, "[\u00A0\u2002-\u200A\u202F\u205F\u3000]", " ");
        return joined;
    }

    public sealed record TextReplacement(int MatchIndex, int MatchLength, string NewText);
    public sealed record AppliedEdits(string BaseContent, string NewContent, List<TextReplacement> Replacements);

    private sealed record FuzzyResult(bool Found, int Index, int MatchLength, bool UsedFuzzy, string ContentForReplacement);

    private static FuzzyResult FuzzyFind(string content, string oldText)
    {
        var exact = content.IndexOf(oldText, StringComparison.Ordinal);
        if (exact >= 0) return new FuzzyResult(true, exact, oldText.Length, false, content);
        var fuzzyContent = NormalizeForFuzzyMatch(content);
        var fuzzyOld = NormalizeForFuzzyMatch(oldText);
        var idx = fuzzyContent.IndexOf(fuzzyOld, StringComparison.Ordinal);
        return idx >= 0 ? new FuzzyResult(true, idx, fuzzyOld.Length, true, fuzzyContent) : new FuzzyResult(false, -1, 0, false, content);
    }

    private static int CountOccurrences(string content, string oldText)
    {
        var fc = NormalizeForFuzzyMatch(content);
        var fo = NormalizeForFuzzyMatch(oldText);
        if (fo.Length == 0) return 0;
        var count = 0;
        var index = 0;
        while ((index = fc.IndexOf(fo, index, StringComparison.Ordinal)) >= 0)
        {
            count++;
            index += fo.Length;
        }
        return count;
    }

    public static AppliedEdits ApplyEditsToNormalizedContent(string normalizedContent, List<(string OldText, string NewText)> edits, string path)
    {
        var normalizedEdits = edits.Select(e => (OldText: NormalizeToLf(e.OldText), NewText: NormalizeToLf(e.NewText))).ToList();
        for (var i = 0; i < normalizedEdits.Count; i++)
        {
            if (normalizedEdits[i].OldText.Length == 0)
                throw new ToolException(normalizedEdits.Count == 1 ? $"oldText must not be empty in {path}." : $"edits[{i}].oldText must not be empty in {path}.");
        }
        var initial = normalizedEdits.Select(e => FuzzyFind(normalizedContent, e.OldText)).ToList();
        var usedFuzzy = initial.Any(m => m.UsedFuzzy);
        var replacementBase = usedFuzzy ? NormalizeForFuzzyMatch(normalizedContent) : normalizedContent;
        var matched = new List<(int EditIndex, int MatchIndex, int MatchLength, string NewText)>();
        for (var i = 0; i < normalizedEdits.Count; i++)
        {
            var edit = normalizedEdits[i];
            var match = FuzzyFind(replacementBase, edit.OldText);
            if (!match.Found)
            {
                throw new ToolException(normalizedEdits.Count == 1
                    ? $"Could not find the exact text in {path}. The old text must match exactly including all whitespace and newlines."
                    : $"Could not find edits[{i}] in {path}. The oldText must match exactly including all whitespace and newlines.");
            }
            var occurrences = CountOccurrences(replacementBase, edit.OldText);
            if (occurrences > 1)
            {
                throw new ToolException(normalizedEdits.Count == 1
                    ? $"Found {occurrences} occurrences of the text in {path}. The text must be unique. Please provide more context to make it unique."
                    : $"Found {occurrences} occurrences of edits[{i}] in {path}. Each oldText must be unique. Please provide more context to make it unique.");
            }
            matched.Add((i, match.Index, match.MatchLength, edit.NewText));
        }
        matched.Sort((a, b) => a.MatchIndex.CompareTo(b.MatchIndex));
        for (var i = 1; i < matched.Count; i++)
        {
            var prev = matched[i - 1];
            var cur = matched[i];
            if (prev.MatchIndex + prev.MatchLength > cur.MatchIndex)
                throw new ToolException($"edits[{prev.EditIndex}] and edits[{cur.EditIndex}] overlap in {path}. Merge them into one edit or target disjoint regions.");
        }
        var baseContent = normalizedContent;
        var replacements = usedFuzzy
            ? WidenReplacementsToLines(normalizedContent, replacementBase, matched.Select(m => new TextReplacement(m.MatchIndex, m.MatchLength, m.NewText)).ToList())
            : matched.Select(m => new TextReplacement(m.MatchIndex, m.MatchLength, m.NewText)).ToList();
        var newContent = ApplyReplacements(baseContent, replacements);
        if (baseContent == newContent)
            throw new ToolException(normalizedEdits.Count == 1
                ? $"No changes made to {path}. The replacement produced identical content. This might indicate an issue with special characters or the text not existing as expected."
                : $"No changes made to {path}. The replacements produced identical content.");
        return new AppliedEdits(baseContent, newContent, replacements);
    }

    private static string ApplyReplacements(string content, List<TextReplacement> replacements, int offset = 0)
    {
        var result = content;
        for (var i = replacements.Count - 1; i >= 0; i--)
        {
            var r = replacements[i];
            var idx = r.MatchIndex - offset;
            result = result[..idx] + r.NewText + result[(idx + r.MatchLength)..];
        }
        return result;
    }

    public static string ApplyReplacementsToOriginal(string originalContent, List<TextReplacement> replacements)
    {
        var crlfBefore = 0;
        var nextCrlf = originalContent.IndexOf("\r\n", StringComparison.Ordinal);
        int ToOriginal(int offset)
        {
            while (nextCrlf != -1 && nextCrlf - crlfBefore < offset)
            {
                crlfBefore++;
                nextCrlf = originalContent.IndexOf("\r\n", nextCrlf + 2, StringComparison.Ordinal);
            }
            return offset + crlfBefore;
        }
        var parts = new List<string>();
        var endsWithCr = false;
        void Push(string part)
        {
            if (part.Length == 0) return;
            if (endsWithCr && part[0] == '\n') parts.Add("\n");
            parts.Add(part);
            endsWithCr = part[^1] == '\r';
        }
        var position = 0;
        foreach (var r in replacements)
        {
            var start = ToOriginal(r.MatchIndex);
            Push(originalContent[position..start]);
            var ending = GetLineEndingAt(originalContent, start);
            Push(ending == "\n" ? r.NewText : r.NewText.Replace("\n", ending));
            position = ToOriginal(r.MatchIndex + r.MatchLength);
        }
        Push(originalContent[position..]);
        return string.Concat(parts);
    }

    private static string GetLineEndingAt(string content, int offset)
    {
        var lf = content.IndexOf('\n', Math.Min(offset, content.Length));
        if (lf == -1 && offset > 0) lf = content.LastIndexOf('\n', Math.Min(offset, content.Length - 1));
        if (lf == -1) return content.Contains('\r') ? "\r" : "\n";
        return lf > 0 && content[lf - 1] == '\r' ? "\r\n" : "\n";
    }

    private static List<(int Start, int End)> LineSpans(string content)
    {
        var spans = new List<(int, int)>();
        var offset = 0;
        foreach (Match m in Regex.Matches(content, @"[^\n]*\n|[^\n]+"))
        {
            spans.Add((offset, offset + m.Length));
            offset += m.Length;
        }
        return spans;
    }

    private static List<TextReplacement> WidenReplacementsToLines(string originalContent, string baseContent, List<TextReplacement> replacements)
    {
        var originalLines = LineSpans(originalContent);
        var baseLines = LineSpans(baseContent);
        if (originalLines.Count != baseLines.Count)
            throw new ToolException("Cannot preserve unchanged lines because the base content has a different line count.");
        var groups = new List<(int StartLine, int EndLine, List<TextReplacement> Replacements)>();
        foreach (var replacement in replacements.OrderBy(r => r.MatchIndex))
        {
            var startLine = -1;
            for (var i = 0; i < baseLines.Count; i++)
            {
                if (replacement.MatchIndex >= baseLines[i].Start && replacement.MatchIndex < baseLines[i].End) { startLine = i; break; }
            }
            if (startLine == -1) throw new ToolException("Replacement range is outside the base content.");
            var endLine = startLine;
            var replacementEnd = replacement.MatchIndex + replacement.MatchLength;
            while (endLine < baseLines.Count && baseLines[endLine].End < replacementEnd) endLine++;
            if (endLine >= baseLines.Count) throw new ToolException("Replacement range is outside the base content.");
            endLine++;
            var current = groups.Count > 0 ? groups[^1] : default;
            if (groups.Count > 0 && startLine < current.EndLine)
            {
                current.EndLine = Math.Max(current.EndLine, endLine);
                current.Replacements.Add(replacement);
                groups[^1] = current;
            }
            else
            {
                groups.Add((startLine, endLine, [replacement]));
            }
        }
        var result = new List<TextReplacement>();
        foreach (var g in groups)
        {
            var groupStart = baseLines[g.StartLine].Start;
            var groupEnd = baseLines[g.EndLine - 1].End;
            var originalStart = originalLines[g.StartLine].Start;
            var originalEnd = originalLines[g.EndLine - 1].End;
            var newText = ApplyReplacements(baseContent[groupStart..groupEnd], g.Replacements, groupStart);
            result.Add(new TextReplacement(originalStart, originalEnd - originalStart, newText));
        }
        return result;
    }

    private sealed record DiffResult(string Diff, string Patch, int? FirstChangedLine);

    private static DiffResult GenerateEditDiff(string path, string baseContent, string newContent, List<TextReplacement> replacements)
    {
        var lineNumWidth = Math.Max(CountLines(baseContent), CountLines(newContent)).ToString().Length;
        var skipMarker = " " + new string(' ', lineNumWidth) + " ...";
        var output = new List<string>();
        var hunks = new List<Hunk>();
        int? firstChangedLine = null;
        foreach (var window in GetDiffWindows(baseContent, replacements))
        {
            var oldText = baseContent[window.OldStart..window.OldEnd];
            var newText = newContent[window.NewStart..window.NewEnd];
            var shown = FormatDisplayDiff(DiffLines(oldText, newText), window.OldLine + 1, window.NewLine + 1, lineNumWidth, 4);
            firstChangedLine ??= shown.FirstChangedLine;
            if (output.Count > 0 && output[^1] == skipMarker && shown.Output.Count > 0 && shown.Output[0] == skipMarker)
                shown.Output.RemoveAt(0);
            output.AddRange(shown.Output);
            var patchHunks = StructuredPatch(path, oldText, newText, 4);
            foreach (var h in patchHunks)
                hunks.Add(h with { OldStart = h.OldStart + window.OldLine, NewStart = h.NewStart + window.NewLine });
        }
        var patch = FormatPatch(path, hunks);
        return new DiffResult(string.Join("\n", output), patch, firstChangedLine);
    }

    private static int CountLines(string text) => text.Count(c => c == '\n') + 1;

    private sealed record DiffWindow(int OldStart, int OldEnd, int OldLine, int NewStart, int NewEnd, int NewLine);

    private static int LineStartBefore(string text, int offset) => offset == 0 ? 0 : text.LastIndexOf('\n', offset - 1) + 1;

    private static List<DiffWindow> GetDiffWindows(string baseContent, List<TextReplacement> replacements)
    {
        var windows = new List<DiffWindow>();
        var offsetDelta = 0;
        var lineDelta = 0;
        var cursorOffset = 0;
        var cursorLine = 0;
        foreach (var replacement in replacements)
        {
            var matchEnd = replacement.MatchIndex + replacement.MatchLength;
            var start = LineStartBefore(baseContent, replacement.MatchIndex);
            for (var i = 0; i < 32 && start > 0; i++) start = LineStartBefore(baseContent, start - 1);
            var end = matchEnd;
            for (var i = 0; i <= 32 && end < baseContent.Length; i++)
            {
                var lf = baseContent.IndexOf('\n', i == 0 ? Math.Max(matchEnd - 1, replacement.MatchIndex) : end);
                end = lf == -1 ? baseContent.Length : lf + 1;
                if (end == baseContent.Length) break;
            }
            var replacementOffsetDelta = replacement.NewText.Length - replacement.MatchLength;
            var replacementLineDelta = replacement.NewText.Count(c => c == '\n') - baseContent[replacement.MatchIndex..matchEnd].Count(c => c == '\n');
            if (windows.Count > 0 && start <= windows[^1].OldEnd)
            {
                var prev = windows[^1];
                var newEnd = Math.Max(prev.OldEnd, end) + offsetDelta + replacementOffsetDelta;
                windows[^1] = prev with { OldEnd = Math.Max(prev.OldEnd, end), NewEnd = newEnd };
            }
            else
            {
                cursorLine += baseContent[cursorOffset..start].Count(c => c == '\n');
                cursorOffset = start;
                windows.Add(new DiffWindow(start, end, cursorLine, start + offsetDelta, end + offsetDelta + replacementOffsetDelta, cursorLine + lineDelta));
            }
            offsetDelta += replacementOffsetDelta;
            lineDelta += replacementLineDelta;
        }
        return windows;
    }

    private sealed record LinePart(bool Added, bool Removed, string Value);

    private static List<LinePart> DiffLines(string oldText, string newText)
    {
        // LCS over lines, split preserving newlines like jsdiff diffLines.
        static List<string> Split(string text)
        {
            if (text.Length == 0) return [];
            var lines = Regex.Matches(text, @"[^\n]*\n|[^\n]+").Select(m => m.Value).ToList();
            return lines;
        }
        var a = Split(oldText);
        var b = Split(newText);
        var n = a.Count;
        var m = b.Count;
        var lcs = new int[n + 1, m + 1];
        for (var i = n - 1; i >= 0; i--)
            for (var j = m - 1; j >= 0; j--)
                lcs[i, j] = a[i] == b[j] ? lcs[i + 1, j + 1] + 1 : Math.Max(lcs[i + 1, j], lcs[i, j + 1]);
        var parts = new List<LinePart>();
        var x = 0; var y = 0;
        while (x < n && y < m)
        {
            if (a[x] == b[y])
            {
                parts.Add(new LinePart(false, false, a[x]));
                x++; y++;
            }
            else if (lcs[x + 1, y] >= lcs[x, y + 1])
            {
                parts.Add(new LinePart(false, true, a[x]));
                x++;
            }
            else
            {
                parts.Add(new LinePart(true, false, b[y]));
                y++;
            }
        }
        while (x < n) parts.Add(new LinePart(false, true, a[x++]));
        while (y < m) parts.Add(new LinePart(true, false, b[y++]));
        // Merge adjacent parts of the same kind like jsdiff.
        var merged = new List<LinePart>();
        foreach (var p in parts)
        {
            if (merged.Count > 0 && merged[^1].Added == p.Added && merged[^1].Removed == p.Removed)
                merged[^1] = merged[^1] with { Value = merged[^1].Value + p.Value };
            else merged.Add(p);
        }
        return merged;
    }

    private static (List<string> Output, int? FirstChangedLine) FormatDisplayDiff(List<LinePart> parts, int oldStartLine, int newStartLine, int lineNumWidth, int contextLines)
    {
        var output = new List<string>();
        var oldLineNum = oldStartLine;
        var newLineNum = newStartLine;
        var lastWasChange = false;
        int? firstChangedLine = null;
        for (var i = 0; i < parts.Count; i++)
        {
            var part = parts[i];
            var raw = part.Value.Split('\n').ToList();
            if (raw.Count > 0 && raw[^1] == "") raw.RemoveAt(raw.Count - 1);
            if (part.Added || part.Removed)
            {
                firstChangedLine ??= newLineNum;
                foreach (var line in raw)
                {
                    if (part.Added)
                    {
                        output.Add($"+{newLineNum.ToString().PadLeft(lineNumWidth)} {line}");
                        newLineNum++;
                    }
                    else
                    {
                        output.Add($"-{oldLineNum.ToString().PadLeft(lineNumWidth)} {line}");
                        oldLineNum++;
                    }
                }
                lastWasChange = true;
            }
            else
            {
                var nextChange = i < parts.Count - 1 && (parts[i + 1].Added || parts[i + 1].Removed);
                var hasLeading = lastWasChange;
                var hasTrailing = nextChange;
                if (hasLeading && hasTrailing)
                {
                    if (raw.Count <= contextLines * 2)
                    {
                        foreach (var line in raw)
                        {
                            output.Add($" {oldLineNum.ToString().PadLeft(lineNumWidth)} {line}");
                            oldLineNum++; newLineNum++;
                        }
                    }
                    else
                    {
                        var leading = raw.Take(contextLines).ToList();
                        var trailing = raw.TakeLast(contextLines).ToList();
                        var skipped = raw.Count - leading.Count - trailing.Count;
                        foreach (var line in leading)
                        {
                            output.Add($" {oldLineNum.ToString().PadLeft(lineNumWidth)} {line}");
                            oldLineNum++; newLineNum++;
                        }
                        output.Add($" {new string(' ', lineNumWidth)} ...");
                        oldLineNum += skipped; newLineNum += skipped;
                        foreach (var line in trailing)
                        {
                            output.Add($" {oldLineNum.ToString().PadLeft(lineNumWidth)} {line}");
                            oldLineNum++; newLineNum++;
                        }
                    }
                }
                else if (hasLeading)
                {
                    var shown = raw.Take(contextLines).ToList();
                    var skipped = raw.Count - shown.Count;
                    foreach (var line in shown)
                    {
                        output.Add($" {oldLineNum.ToString().PadLeft(lineNumWidth)} {line}");
                        oldLineNum++; newLineNum++;
                    }
                    if (skipped > 0)
                    {
                        output.Add($" {new string(' ', lineNumWidth)} ...");
                        oldLineNum += skipped; newLineNum += skipped;
                    }
                }
                else if (hasTrailing)
                {
                    var skipped = Math.Max(0, raw.Count - contextLines);
                    if (skipped > 0)
                    {
                        output.Add($" {new string(' ', lineNumWidth)} ...");
                        oldLineNum += skipped; newLineNum += skipped;
                    }
                    foreach (var line in raw.Skip(skipped))
                    {
                        output.Add($" {oldLineNum.ToString().PadLeft(lineNumWidth)} {line}");
                        oldLineNum++; newLineNum++;
                    }
                }
                else
                {
                    oldLineNum += raw.Count; newLineNum += raw.Count;
                }
                lastWasChange = false;
            }
        }
        return (output, firstChangedLine);
    }

    private sealed record Hunk(int OldStart, int OldLines, int NewStart, int NewLines, List<HunkLine> Lines);
    private sealed record HunkLine(char Kind, string Text, bool NoNewline = false);

    private static List<Hunk> StructuredPatch(string path, string oldText, string newText, int contextLines)
    {
        var oldLines = SplitKeepEmpty(oldText);
        var newLines = SplitKeepEmpty(newText);
        var parts = DiffLinesNoNewline(oldLines, newLines);
        var hunks = new List<Hunk>();
        var oldLine = 1;
        var newLine = 1;
        var lines = new List<HunkLine>();
        var hunkOldStart = 0;
        var hunkNewStart = 0;
        var hunkOldCount = 0;
        var hunkNewCount = 0;
        for (var i = 0; i < parts.Count; i++)
        {
            if (parts[i].Added || parts[i].Removed)
            {
                if (lines.Count == 0)
                {
                    hunkOldStart = oldLine;
                    hunkNewStart = newLine;
                }
                foreach (var line in parts[i].Lines)
                {
                    if (parts[i].Added)
                    {
                        lines.Add(MakeHunkLine('+', line));
                        newLine++;
                        hunkNewCount++;
                    }
                    else
                    {
                        lines.Add(MakeHunkLine('-', line));
                        oldLine++;
                        hunkOldCount++;
                    }
                }
            }
            else
            {
                var nextChange = i < parts.Count - 1 && (parts[i + 1].Added || parts[i + 1].Removed);
                var prevChange = i > 0 && (parts[i - 1].Added || parts[i - 1].Removed);
                var take = parts[i].Lines;
                if (!prevChange && !nextChange) take = [];
                else if (!prevChange && nextChange) take = take.TakeLast(contextLines).ToList();
                else if (prevChange && !nextChange) take = take.Take(contextLines).ToList();
                if (lines.Count == 0 && take.Count > 0)
                {
                    hunkOldStart = oldLine;
                    hunkNewStart = newLine;
                }
                foreach (var line in take)
                {
                    lines.Add(MakeHunkLine(' ', line));
                    oldLine++; newLine++;
                    hunkOldCount++; hunkNewCount++;
                }
                if (nextChange)
                {
                    // Continue current hunk.
                }
                else if (lines.Count > 0)
                {
                    // Keep hunk open for trailing context; finalize when far from next change.
                    var nextChangeIndex = i + 1;
                    while (nextChangeIndex < parts.Count && !(parts[nextChangeIndex].Added || parts[nextChangeIndex].Removed)) nextChangeIndex++;
                    if (nextChangeIndex >= parts.Count)
                    {
                        hunks.Add(new Hunk(hunkOldStart, hunkOldCount, hunkNewStart, hunkNewCount, lines));
                        lines = new List<HunkLine>();
                        hunkOldCount = 0; hunkNewCount = 0;
                    }
                    else
                    {
                        // Determine gap lines between changes.
                        var gap = 0;
                        for (var j = i + 1; j < nextChangeIndex; j++) gap += parts[j].Lines.Count;
                        if (gap >= contextLines * 2)
                        {
                            hunks.Add(new Hunk(hunkOldStart, hunkOldCount, hunkNewStart, hunkNewCount, lines));
                            lines = new List<HunkLine>();
                            hunkOldCount = 0; hunkNewCount = 0;
                        }
                    }
                }
            }
        }
        if (lines.Count > 0) hunks.Add(new Hunk(hunkOldStart, hunkOldCount, hunkNewStart, hunkNewCount, lines));
        return hunks;
    }

    private static List<string> SplitKeepEmpty(string text)
    {
        if (text.Length == 0) return [];
        return Regex.Matches(text, @"[^\n]*\n|[^\n]+").Select(m => m.Value).ToList();
    }

    private static HunkLine MakeHunkLine(char kind, string raw)
    {
        var noNewline = raw.Length > 0 && !raw.EndsWith('\n');
        var text = raw.EndsWith('\n') ? raw[..^1] : raw;
        return new HunkLine(kind, text, noNewline);
    }

    private sealed record DiffPart(bool Added, bool Removed, List<string> Lines);

    private static List<DiffPart> DiffLinesNoNewline(List<string> a, List<string> b)
    {
        var n = a.Count; var m = b.Count;
        var lcs = new int[n + 1, m + 1];
        for (var i = n - 1; i >= 0; i--)
            for (var j = m - 1; j >= 0; j--)
                lcs[i, j] = a[i] == b[j] ? lcs[i + 1, j + 1] + 1 : Math.Max(lcs[i + 1, j], lcs[i, j + 1]);
        var parts = new List<DiffPart>();
        var x = 0; var y = 0;
        while (x < n || y < m)
        {
            if (x < n && y < m && a[x] == b[y])
            {
                if (parts.Count == 0 || parts[^1].Added || parts[^1].Removed) parts.Add(new DiffPart(false, false, []));
                parts[^1].Lines.Add(a[x]); x++; y++;
            }
            else if (x < n && (y >= m || lcs[x + 1, y] >= lcs[x, y + 1]))
            {
                if (parts.Count == 0 || !parts[^1].Removed || parts[^1].Added) parts.Add(new DiffPart(false, true, []));
                parts[^1].Lines.Add(a[x]); x++;
            }
            else
            {
                if (parts.Count == 0 || !parts[^1].Added || parts[^1].Removed) parts.Add(new DiffPart(true, false, []));
                parts[^1].Lines.Add(b[y]); y++;
            }
        }
        return parts;
    }

    private static string FormatPatch(string path, List<Hunk> hunks)
    {
        if (hunks.Count == 0) return "";
        var sb = new StringBuilder();
        sb.Append($"--- {path}\n");
        sb.Append($"+++ {path}\n");
        foreach (var h in hunks)
        {
            sb.Append($"@@ -{h.OldStart},{h.OldLines} +{h.NewStart},{h.NewLines} @@\n");
            foreach (var l in h.Lines)
            {
                sb.Append(l.Kind).Append(l.Text).Append('\n');
                if (l.NoNewline) sb.Append("\\ No newline at end of file\n");
            }
        }
        return sb.ToString();
    }
}
