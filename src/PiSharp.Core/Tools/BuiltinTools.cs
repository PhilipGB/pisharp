using System.Diagnostics;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using PiSharp.Core.Json;
using PiSharp.Core.Paths;
using PiSharp.Core.Util;

namespace PiSharp.Core.Tools;

internal static class ToolSchemas
{
    public static readonly JsonObject Constrained = new() { ["type"] = "json_schema", ["strict"] = "prefer" };

    public static JsonObject Read => new()
    {
        ["name"] = "read",
        ["description"] = $"Read the contents of a file. Supports text files and images (jpg, png, gif, webp, bmp). Images are sent as attachments. For text files, output is truncated to {Truncate.DefaultMaxLines} lines or {Truncate.DefaultMaxBytes / 1024}KB (whichever is hit first). Use offset/limit for large files. When you need the full file, continue with offset until complete.",
        ["parameters"] = new JsonObject
        {
            ["type"] = "object",
            ["required"] = new JsonArray("path"),
            ["properties"] = new JsonObject
            {
                ["path"] = new JsonObject { ["type"] = "string", ["description"] = "Path to the file to read (relative or absolute)" },
                ["offset"] = new JsonObject { ["type"] = "number", ["description"] = "Line number to start reading from (1-indexed)" },
                ["limit"] = new JsonObject { ["type"] = "number", ["description"] = "Maximum number of lines to read" },
            },
        },
        ["constrainedSampling"] = Constrained.DeepClone(),
    };

    public static JsonObject Bash => new()
    {
        ["name"] = "bash",
        ["description"] = $"Execute a bash command in the current working directory. Returns stdout and stderr. Output is truncated to last {Truncate.DefaultMaxLines} lines or {Truncate.DefaultMaxBytes / 1024}KB (whichever is hit first). If truncated, full output is saved to a temp file. Optionally provide a timeout in seconds.",
        ["parameters"] = new JsonObject
        {
            ["type"] = "object",
            ["required"] = new JsonArray("command"),
            ["properties"] = new JsonObject
            {
                ["command"] = new JsonObject { ["type"] = "string", ["description"] = "Shell command to execute" },
                ["timeout"] = new JsonObject { ["type"] = "number", ["description"] = "Timeout in seconds (optional, no default timeout)" },
            },
        },
        ["constrainedSampling"] = Constrained.DeepClone(),
    };

    public static JsonObject PowerShell => new()
    {
        ["name"] = "powershell",
        ["description"] = $"Execute a PowerShell command in the current working directory. Returns stdout and stderr. Output is truncated to last {Truncate.DefaultMaxLines} lines or {Truncate.DefaultMaxBytes / 1024}KB (whichever is hit first). If truncated, full output is saved to a temp file. Optionally provide a timeout in seconds.",
        ["parameters"] = new JsonObject
        {
            ["type"] = "object",
            ["required"] = new JsonArray("command"),
            ["properties"] = new JsonObject
            {
                ["command"] = new JsonObject { ["type"] = "string", ["description"] = "Shell command to execute" },
                ["timeout"] = new JsonObject { ["type"] = "number", ["description"] = "Timeout in seconds (optional, no default timeout)" },
            },
        },
    };

    public static JsonObject Edit => new()
    {
        ["name"] = "edit",
        ["description"] = "Edit a single file using exact text replacement. Every edits[].oldText must match a unique, non-overlapping region of the original file. If two changes affect the same block or nearby lines, merge them into one edit instead of emitting overlapping edits. Do not include large unchanged regions just to connect distant changes.",
        ["parameters"] = new JsonObject
        {
            ["type"] = "object",
            ["required"] = new JsonArray("path", "edits"),
            ["properties"] = new JsonObject
            {
                ["path"] = new JsonObject { ["type"] = "string", ["description"] = "Path to the file to edit (relative or absolute)" },
                ["edits"] = new JsonObject
                {
                    ["type"] = "array",
                    ["items"] = new JsonObject
                    {
                        ["type"] = "object",
                        ["required"] = new JsonArray("oldText", "newText"),
                        ["properties"] = new JsonObject
                        {
                            ["oldText"] = new JsonObject { ["type"] = "string", ["description"] = "Exact text for one targeted replacement. It must be unique in the original file and must not overlap with any other edits[].oldText in the same call." },
                            ["newText"] = new JsonObject { ["type"] = "string", ["description"] = "Replacement text for this targeted edit." },
                        },
                    },
                    ["description"] = "One or more targeted replacements. Each edit is matched against the original file, not incrementally. Do not include overlapping or nested edits. If two changes touch the same block or nearby lines, merge them into one edit instead.",
                },
            },
        },
        ["constrainedSampling"] = Constrained.DeepClone(),
    };

    public static JsonObject Write => new()
    {
        ["name"] = "write",
        ["description"] = "Write content to a file. Creates the file if it doesn't exist, overwrites if it does. Automatically creates parent directories.",
        ["parameters"] = new JsonObject
        {
            ["type"] = "object",
            ["required"] = new JsonArray("path", "content"),
            ["properties"] = new JsonObject
            {
                ["path"] = new JsonObject { ["type"] = "string", ["description"] = "Path to the file to write (relative or absolute)" },
                ["content"] = new JsonObject { ["type"] = "string", ["description"] = "Content to write to the file" },
            },
        },
        ["constrainedSampling"] = Constrained.DeepClone(),
    };

    public static JsonObject Grep => new()
    {
        ["name"] = "grep",
        ["description"] = $"Search file contents for a pattern. Returns matching lines with file paths and line numbers. Respects .gitignore. Output is truncated to 100 matches or {Truncate.DefaultMaxBytes / 1024}KB (whichever is hit first). Long lines are truncated to {Truncate.GrepMaxLineLength} chars.",
        ["parameters"] = new JsonObject
        {
            ["type"] = "object",
            ["required"] = new JsonArray("pattern"),
            ["properties"] = new JsonObject
            {
                ["pattern"] = new JsonObject { ["type"] = "string", ["description"] = "Search pattern (regex or literal string)" },
                ["path"] = new JsonObject { ["type"] = "string", ["description"] = "Directory or file to search (default: current directory)" },
                ["glob"] = new JsonObject { ["type"] = "string", ["description"] = "Filter files by glob pattern relative to path, e.g. 'src/**/*.ts'. Without '/', e.g. '*.ts', it matches file names at any depth" },
                ["ignoreCase"] = new JsonObject { ["type"] = "boolean", ["description"] = "Case-insensitive search (default: false)" },
                ["literal"] = new JsonObject { ["type"] = "boolean", ["description"] = "Treat pattern as literal string instead of regex (default: false)" },
                ["context"] = new JsonObject { ["type"] = "number", ["description"] = "Number of lines to show before and after each match (default: 0)" },
                ["limit"] = new JsonObject { ["type"] = "number", ["description"] = "Maximum number of matches to return (default: 100)" },
            },
        },
    };

    public static JsonObject Find => new()
    {
        ["name"] = "find",
        ["description"] = $"Search for files by glob pattern. Returns matching file paths relative to the search directory. Respects .gitignore. Output is truncated to 1000 results or {Truncate.DefaultMaxBytes / 1024}KB (whichever is hit first).",
        ["parameters"] = new JsonObject
        {
            ["type"] = "object",
            ["required"] = new JsonArray("pattern"),
            ["properties"] = new JsonObject
            {
                ["pattern"] = new JsonObject { ["type"] = "string", ["description"] = "Glob pattern relative to the search directory, e.g. 'src/**/*.ts'. Without '/', e.g. '*.ts', it matches file names at any depth" },
                ["path"] = new JsonObject { ["type"] = "string", ["description"] = "Directory to search in (default: current directory)" },
                ["limit"] = new JsonObject { ["type"] = "number", ["description"] = "Maximum number of results (default: 1000)" },
            },
        },
    };

    public static JsonObject Ls => new()
    {
        ["name"] = "ls",
        ["description"] = $"List directory contents. Returns entries sorted alphabetically, with '/' suffix for directories. Includes dotfiles. Output is truncated to 500 entries or {Truncate.DefaultMaxBytes / 1024}KB (whichever is hit first).",
        ["parameters"] = new JsonObject
        {
            ["type"] = "object",
            ["properties"] = new JsonObject
            {
                ["path"] = new JsonObject { ["type"] = "string", ["description"] = "Directory to list (default: current directory)" },
                ["limit"] = new JsonObject { ["type"] = "number", ["description"] = "Maximum number of entries to return (default: 500)" },
            },
        },
    };
}

internal static class PathCandidates
{
    private static readonly Regex UnicodeSpaces = new(@"[\u00A0\u2000-\u200A\u202F\u205F\u3000]", RegexOptions.Compiled);

    public sealed record Candidate(string Spelling, string AbsolutePath);

    public static List<Candidate> ReadCandidates(string filePath, string cwd)
    {
        var result = new List<Candidate>();
        var seen = new HashSet<string>();
        foreach (var spelling in Spellings(filePath))
        {
            var absolute = PiPaths.ResolvePath(spelling, cwd);
            if (seen.Add(absolute)) result.Add(new Candidate(spelling, absolute));
        }
        return result;
    }

    private static List<string> Spellings(string filePath) =>
        filePath.StartsWith("file://", StringComparison.OrdinalIgnoreCase) ? [filePath, .. UrlForms(filePath)] : Forms(filePath);

    private static List<string> Forms(string path)
    {
        var result = new List<string>(Variants(path));
        result.AddRange(Variants(UnicodeSpaces.Replace(path, " ")));
        return result;
    }

    private static List<string> Variants(string filePath)
    {
        var decomposed = filePath.Normalize(NormalizationForm.FormD);
        return
        [
            filePath,
            Regex.Replace(filePath, @" (AM|PM)\.", "\u202F$1.", RegexOptions.IgnoreCase),
            decomposed,
            filePath.Replace('\'', '\u2019'),
            decomposed.Replace('\'', '\u2019'),
        ];
    }

    private static List<string> UrlForms(string href)
    {
        try
        {
            var uri = new Uri(href);
            var rawNames = uri.AbsolutePath.Split('/');
            var names = rawNames.Select(n => Forms(Uri.UnescapeDataString(n))).ToList();
            var changed = new HashSet<string>();
            for (var form = 1; form < names[0].Count; form++)
            {
                if (names.All(n => n[form] == n[0])) continue;
                var path = string.Join("/", names.Select(n => Uri.EscapeDataString(n[form]).Replace("%3A", ":", StringComparison.OrdinalIgnoreCase)));
                changed.Add($"{uri.Scheme}://{uri.Authority}{path}");
            }
            return changed.ToList();
        }
        catch { return []; }
    }

    public static (Candidate Candidate, string? Error) FindExisting(List<Candidate> candidates, Func<string, bool> exists, CancellationToken ct)
    {
        if (candidates.Count == 1) return (candidates[0], null);
        foreach (var c in candidates)
        {
            ct.ThrowIfCancellationRequested();
            if (exists(c.AbsolutePath)) return (c, null);
        }
        return (candidates[0], "ENOENT");
    }

    public static bool LocalExists(string path)
    {
        try
        {
            File.GetAttributes(path);
            return true;
        }
        catch (FileNotFoundException) { return false; }
        catch (DirectoryNotFoundException) { return false; }
        catch (IOException)
        {
            // Could be a dangling symlink or other lstat-able entry.
            try { return new FileInfo(path).LinkTarget is not null; } catch { return false; }
        }
        catch (UnauthorizedAccessException) { return true; }
    }

    public static string? CheckAccessError(string path)
    {
        if (!File.Exists(path) && !Directory.Exists(path))
        {
            try { File.GetAttributes(path); return null; } catch { return "ENOENT: no such file or directory"; }
        }
        return null;
    }
}


public sealed class ReadTool : ITool
{
    public string Name => "read";
    public JsonObject Declaration => ToolSchemas.Read;
    public string? PromptSnippet => "Read file contents";
    public IReadOnlyList<string> PromptGuidelines => ["Use read to examine files instead of cat or sed."];

    public async Task<ToolResult> ExecuteAsync(string toolCallId, JsonObject args, ToolContext ctx, Func<JsonObject, Task>? onUpdate, CancellationToken ct)
    {
        if (ct.IsCancellationRequested) throw new ToolException("Operation aborted");
        var path = PiJson.Str(args, "path")!;
        var offset = PiJson.Double(args, "offset");
        var limit = PiJson.Double(args, "limit");
        var candidates = PathCandidates.ReadCandidates(path, ctx.Cwd);
        var lookup = PathCandidates.FindExisting(candidates, PathCandidates.LocalExists, ct);
        var cand = lookup.Candidate;
        if (lookup.Error is not null || (!File.Exists(cand.AbsolutePath) && !Directory.Exists(cand.AbsolutePath)))
            throw new ToolException($"ENOENT: no such file or directory, access '{cand.AbsolutePath}'");
        var mime = DetectImageMime(cand.AbsolutePath);
        if (mime is not null)
        {
            var bytes = await File.ReadAllBytesAsync(cand.AbsolutePath, ct);
            var data = Convert.ToBase64String(bytes);
            var content = new JsonArray
            {
                new JsonObject { ["type"] = "text", ["text"] = $"Read image file [{mime}]" },
                new JsonObject { ["type"] = "image", ["data"] = data, ["mimeType"] = mime },
            };
            JsonNode? imageDetails = null;
            if (ctx.Model is not null && !ctx.Model.Input.Contains("image"))
                imageDetails = new JsonObject { ["imageUnsupportedByModel"] = ctx.Model.Id };
            return new ToolResult
            {
                Content = content,
                Details = imageDetails,
                StructuredContent = new JsonObject { ["type"] = "image", ["data"] = data, ["mimeType"] = mime, ["note"] = $"Read image file [{mime}]" },
            };
        }
        var buffer = await File.ReadAllBytesAsync(cand.AbsolutePath, ct);
        var text = Encoding.UTF8.GetString(buffer);
        var allLines = text.Split('\n');
        var totalFileLines = allLines.Length;
        double startLine = offset is not null && offset.Value != 0 ? Math.Max(0, offset.Value - 1) : 0;
        var startLineDisplay = startLine + 1;
        var streamable = (offset is null || offset.Value == Math.Floor(offset.Value)) &&
            (limit is null || (limit.Value == Math.Floor(limit.Value) && limit.Value >= 0));
        List<string> selected;
        if (streamable)
        {
            var s = (int)startLine;
            int? end = null;
            if (limit is not null) end = (int)Math.Min(s + limit.Value, allLines.Length);
            selected = SliceLines(allLines, s, end);
        }
        else
        {
            double endLine = limit is null ? allLines.Length : Math.Min(startLine + limit.Value, allLines.Length);
            selected = JsSlice(allLines, startLine, endLine);
        }
        var truncation = Truncate.TruncateHead(string.Join("\n", selected));
        if (startLine >= totalFileLines)
            throw new ToolException($"Offset {FormatJsNumber(offset ?? 0)} is beyond end of file ({totalFileLines} lines total)");
        double? userLimitedLines = limit is null ? null : Math.Min(startLine + limit.Value, totalFileLines) - startLine;
        string outputText;
        JsonNode? details = null;
        if (truncation.FirstLineExceedsLimit)
        {
            var firstLineBytes = startLine < allLines.Length ? PiJson.Utf8Bytes(allLines[(int)startLine]) : 0;
            outputText = $"[Line {FormatJsNumber(startLineDisplay)} is {Truncate.FormatSize(firstLineBytes)}, exceeds {Truncate.FormatSize(Truncate.DefaultMaxBytes)} limit. Use bash: sed -n '{FormatJsNumber(startLineDisplay)}p' {cand.Spelling} | head -c {Truncate.DefaultMaxBytes}]";
            details = new JsonObject { ["truncation"] = truncation.ToJson() };
        }
        else if (truncation.Truncated)
        {
            var endLineDisplay = startLineDisplay + truncation.OutputLines - 1;
            var nextOffset = endLineDisplay + 1;
            outputText = truncation.Content;
            if (truncation.TruncatedBy == "lines")
                outputText += $"\n\n[Showing lines {FormatJsNumber(startLineDisplay)}-{FormatJsNumber(endLineDisplay)} of {totalFileLines}. Use offset={FormatJsNumber(nextOffset)} to continue.]";
            else
                outputText += $"\n\n[Showing lines {FormatJsNumber(startLineDisplay)}-{FormatJsNumber(endLineDisplay)} of {totalFileLines} ({Truncate.FormatSize(Truncate.DefaultMaxBytes)} limit). Use offset={FormatJsNumber(nextOffset)} to continue.]";
            details = new JsonObject { ["truncation"] = truncation.ToJson() };
        }
        else if (userLimitedLines is not null && startLine + userLimitedLines.Value < totalFileLines)
        {
            var remaining = totalFileLines - (startLine + userLimitedLines.Value);
            var nextOffset = startLine + userLimitedLines.Value + 1;
            outputText = $"{truncation.Content}\n\n[{FormatJsNumber(remaining)} more lines in file. Use offset={FormatJsNumber(nextOffset)} to continue.]";
        }
        else
        {
            outputText = truncation.Content;
        }
        var result = new ToolResult
        {
            Content = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = outputText }),
            Details = details,
            StructuredContent = JsonValue.Create(outputText),
        };
        return result;
    }

    private static List<string> JsSlice(string[] lines, double start, double end)
    {
        int ToInt(double v) => double.IsNaN(v) ? 0 : double.IsPositiveInfinity(v) ? int.MaxValue : double.IsNegativeInfinity(v) ? int.MinValue : (int)Math.Truncate(v);
        var sInt = ToInt(start);
        var s = sInt < 0 ? Math.Max(0, lines.Length + sInt) : Math.Min(sInt, lines.Length);
        var eInt = ToInt(end);
        var e = eInt < 0 ? Math.Max(0, lines.Length + eInt) : Math.Min(eInt, lines.Length);
        var result = new List<string>();
        for (var i = s; i < e; i++) result.Add(lines[i]);
        return result;
    }

    private static string FormatJsNumber(double value)
    {
        if (double.IsNaN(value)) return "NaN";
        if (double.IsPositiveInfinity(value)) return "Infinity";
        if (double.IsNegativeInfinity(value)) return "-Infinity";
        if (value == Math.Truncate(value) && Math.Abs(value) < 1e15) return ((long)value).ToString(System.Globalization.CultureInfo.InvariantCulture);
        return value.ToString("G15", System.Globalization.CultureInfo.InvariantCulture);
    }

    private static List<string> SliceLines(string[] lines, int start, int? end)
    {
        var result = new List<string>();
        var s = Math.Max(0, Math.Min(start, lines.Length));
        var e = end is null ? lines.Length : Math.Max(s, Math.Min(end.Value, lines.Length));
        for (var i = s; i < e; i++) result.Add(lines[i]);
        return result;
    }

    private static string? DetectImageMime(string path)
    {
        var ext = Path.GetExtension(path).ToLowerInvariant();
        return ext switch
        {
            ".jpg" or ".jpeg" => "image/jpeg",
            ".png" => "image/png",
            ".gif" => "image/gif",
            ".webp" => "image/webp",
            ".bmp" => "image/bmp",
            _ => null,
        };
    }
}

public sealed class WriteTool : ITool
{
    public string Name => "write";
    public JsonObject Declaration => ToolSchemas.Write;
    public string? PromptSnippet => "Create or overwrite files";
    public IReadOnlyList<string> PromptGuidelines => ["Use write only for new files or complete rewrites."];

    public async Task<ToolResult> ExecuteAsync(string toolCallId, JsonObject args, ToolContext ctx, Func<JsonObject, Task>? onUpdate, CancellationToken ct)
    {
        var path = PiJson.Str(args, "path")!;
        var content = PiJson.Str(args, "content")!;
        var absolute = PiPaths.ResolvePath(path, ctx.Cwd);
        await MutationQueue.LockAsync(absolute, async () =>
        {
            if (ct.IsCancellationRequested) throw new ToolException("Operation aborted");
            var dir = Path.GetDirectoryName(absolute);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            if (ct.IsCancellationRequested) throw new ToolException("Operation aborted");
            await File.WriteAllTextAsync(absolute, content, new UTF8Encoding(false), ct);
            if (ct.IsCancellationRequested) throw new ToolException("Operation aborted");
            return true;
        });
        return new ToolResult
        {
            Content = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = $"Successfully wrote to {path}" }),
        };
    }
}

public sealed class BashTool : ITool
{
    private static readonly Regex TimeoutMessage = new(@"^timeout:([0-9.]+)$", RegexOptions.Compiled);
    public string Name => "bash";
    public JsonObject Declaration => ToolSchemas.Bash;
    public string? PromptSnippet => "Execute bash commands (ls, grep, find, etc.)";
    public IReadOnlyList<string> PromptGuidelines => ["You can inspect PI_* environment variables for current model and session details."];

    public async Task<ToolResult> ExecuteAsync(string toolCallId, JsonObject args, ToolContext ctx, Func<JsonObject, Task>? onUpdate, CancellationToken ct)
    {
        var command = PiJson.Str(args, "command")!;
        var timeout = PiJson.Double(args, "timeout");
        return await ShellTool.RunAsync("bash", "bash", "pi-bash", command, timeout, ctx, onUpdate, ct);
    }
}

internal static class ShellTool
{
    public static async Task<ToolResult> RunAsync(string name, string shellName, string tempPrefix, string command, double? timeout, ToolContext ctx, Func<JsonObject, Task>? onUpdate, CancellationToken ct)
    {
        if (onUpdate is not null)
            await onUpdate(new JsonObject { ["content"] = new JsonArray() });
        double? timeoutMs = null;
        if (timeout is not null)
        {
            if (double.IsNaN(timeout.Value) || double.IsInfinity(timeout.Value) || timeout.Value <= 0)
                throw new ToolException("Invalid timeout: must be a finite number of seconds");
            timeoutMs = timeout.Value * 1000;
            if (timeoutMs > 2147483647)
                throw new ToolException($"Invalid timeout: maximum is {(2147483647 / 1000.0).ToString(System.Globalization.CultureInfo.InvariantCulture)} seconds");
        }
        if (ct.IsCancellationRequested) throw new ToolException("aborted");
        var shell = name == "powershell" ? ResolvePowerShell() : ResolveBash();
        if (!Directory.Exists(ctx.Cwd))
            throw new ToolException($"Working directory does not exist: {ctx.Cwd}\nCannot execute {shellName} commands.");
        var env = BuildEnv(ctx, name);

        using var proc = new Process();
        proc.StartInfo.FileName = shell.File;
        foreach (var a in shell.Args) proc.StartInfo.ArgumentList.Add(a);
        proc.StartInfo.ArgumentList.Add(command);
        proc.StartInfo.WorkingDirectory = ctx.Cwd;
        proc.StartInfo.RedirectStandardOutput = true;
        proc.StartInfo.RedirectStandardError = true;
        proc.StartInfo.RedirectStandardInput = false;
        proc.StartInfo.UseShellExecute = false;
        proc.StartInfo.CreateNoWindow = true;
        foreach (var kv in env)
        {
            proc.StartInfo.Environment[kv.Key] = kv.Value;
        }
        foreach (var k in new[] { "PI_SESSION_ID", "PI_SESSION_FILE", "PI_PROVIDER", "PI_MODEL", "PI_REASONING_LEVEL" })
            if (!env.ContainsKey(k)) proc.StartInfo.Environment.Remove(k);

        var output = new OutputAccumulator(tempPrefix);
        var started = Stopwatch.StartNew();
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        if (timeoutMs is not null) timeoutCts.CancelAfter(TimeSpan.FromMilliseconds(timeoutMs.Value));
        var timedOut = false;
        var aborted = false;
        timeoutCts.Token.Register(() =>
        {
            if (ct.IsCancellationRequested) aborted = true; else timedOut = true;
            try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); } catch { }
        });
        var updateGate = new object();
        long lastUpdateAt = System.Diagnostics.Stopwatch.GetTimestamp();
        var updateDirty = false;
        async Task EmitUpdate(bool force)
        {
            if (onUpdate is null) return;
            JsonObject? payload = null;
            lock (updateGate)
            {
                if (!force && !updateDirty) return;
                updateDirty = false;
                lastUpdateAt = System.Diagnostics.Stopwatch.GetTimestamp();
                var snapNow = output.Snapshot(true);
                payload = new JsonObject
                {
                    ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = snapNow.Content }),
                    ["details"] = detailsFor(snapNow) ?? new JsonObject(),
                };
            }
            if (payload is not null) await onUpdate(payload);
        }
        async Task Handle(Stream stream)
        {
            var buf = new byte[65536];
            while (true)
            {
                int n;
                try { n = await stream.ReadAsync(buf, timeoutCts.Token); }
                catch { break; }
                if (n == 0) break;
                output.Append(buf.AsSpan(0, n).ToArray());
                if (onUpdate is null) continue;
                bool emitNow;
                lock (updateGate)
                {
                    updateDirty = true;
                    var elapsedMs = (System.Diagnostics.Stopwatch.GetTimestamp() - lastUpdateAt) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
                    emitNow = elapsedMs >= 100;
                }
                if (emitNow) await EmitUpdate(true);
            }
        }
        proc.Start();
        var outTask = Handle(proc.StandardOutput.BaseStream);
        var errTask = Handle(proc.StandardError.BaseStream);
        try { await proc.WaitForExitAsync(timeoutCts.Token); }
        catch (OperationCanceledException) { }
        await Task.WhenAll(outTask, errTask);
        try { if (!proc.HasExited) proc.WaitForExit(100); } catch { }
        output.Finish();
        await output.CloseTempFile();
        var snap = output.Snapshot(true);
        if (onUpdate is not null && updateDirty) await EmitUpdate(true);
        var text = snap.Content;
        var details = detailsFor(snap);
        if (snap.Truncation.Truncated)
        {
            var file = snap.FullOutputPath is not null ? $"Full output: {snap.FullOutputPath}"
                : snap.FullOutputError is not null ? $"Could not save the full output: {snap.FullOutputError}" : "";
            var startLine = snap.Truncation.TotalLines - snap.Truncation.OutputLines + 1;
            var endLine = snap.Truncation.TotalLines;
            if (snap.Truncation.LastLinePartial)
            {
                var lastLineSize = Truncate.FormatSize(output.LastLineBytes);
                text += $"\n\n[Showing last {Truncate.FormatSize(snap.Truncation.OutputBytes)} of line {startLine} (line is {lastLineSize}). {file}]";
            }
            else if (snap.Truncation.TruncatedBy == "lines")
                text += $"\n\n[Showing lines {startLine}-{endLine} of {snap.Truncation.TotalLines}. {file}]";
            else
                text += $"\n\n[Showing lines {startLine}-{endLine} of {snap.Truncation.TotalLines} ({Truncate.FormatSize(Truncate.DefaultMaxBytes)} limit). {file}]";
        }
        if (aborted)
        {
            throw new ToolException(AppendStatus(text, "Command aborted"));
        }
        if (timedOut)
        {
            var sec = timeout?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "";
            throw new ToolException(AppendStatus(text, $"Command timed out after {sec} seconds"));
        }
        var exitCode = proc.ExitCode;
        var structured = BuildStructuredContent(output, snap, exitCode, started.Elapsed.TotalSeconds);
        if (exitCode != 0)
        {
            return new ToolResult
            {
                Content = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = AppendStatus(text.Length == 0 ? "(no output)" : text, $"Command exited with code {exitCode}") }),
                Details = details,
                IsError = true,
                ExplicitIsError = true,
                StructuredContent = structured,
            };
        }
        return new ToolResult
        {
            Content = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = text.Length == 0 ? "(no output)" : text }),
            Details = details,
            StructuredContent = structured,
        };
    }

    private static JsonObject BuildStructuredContent(OutputAccumulator output, OutputAccumulator.SnapshotResult snap, int exitCode, double elapsedSeconds)
    {
        const int maxStructuredBytes = 1024 * 1024;
        var full = output.FullText;
        string content;
        bool truncated;
        if (PiJson.Utf8Bytes(full) <= maxStructuredBytes)
        {
            content = full;
            truncated = false;
        }
        else
        {
            var bytes = Encoding.UTF8.GetBytes(full);
            var headBytes = maxStructuredBytes / 2;
            var tailBytes = maxStructuredBytes - headBytes;
            var headText = Encoding.UTF8.GetString(bytes, 0, headBytes);
            var tailStart = bytes.Length - tailBytes;
            while (tailStart < bytes.Length && (bytes[tailStart] & 0xc0) == 0x80) tailStart++;
            var tailText = Encoding.UTF8.GetString(bytes, tailStart, bytes.Length - tailStart);
            content = $"{headText}\n\n[... {bytes.Length - headBytes - tailBytes} bytes omitted ...]\n\n{tailText}";
            truncated = true;
        }
        var result = new JsonObject
        {
            ["output"] = content,
            ["truncated"] = truncated,
        };
        if (truncated && snap.FullOutputPath is not null) result["full_output_path"] = snap.FullOutputPath;
        if (truncated && snap.FullOutputError is not null) result["full_output_error"] = snap.FullOutputError;
        result["exit_code"] = exitCode;
        result["wall_time_seconds"] = Math.Round(elapsedSeconds * 10) / 10;
        return result;
    }

    private static JsonNode? detailsFor(OutputAccumulator.SnapshotResult snap)
    {
        if (!snap.Truncation.Truncated && snap.FullOutputPath is null && snap.FullOutputError is null) return null;
        var o = new JsonObject();
        if (snap.Truncation.Truncated) o["truncation"] = snap.Truncation.ToJson();
        if (snap.FullOutputPath is not null) o["fullOutputPath"] = snap.FullOutputPath;
        if (snap.FullOutputError is not null) o["fullOutputError"] = snap.FullOutputError;
        return o;
    }

    private static string AppendStatus(string text, string status) => text.Length > 0 ? $"{text}\n\n{status}" : status;

    private static (string File, string[] Args) ResolveBash()
    {
        if (File.Exists("/bin/bash")) return ("/bin/bash", ["-c"]);
        var path = FindOnPath("bash");
        if (path is not null) return (path, ["-c"]);
        return ("sh", ["-c"]);
    }

    private static (string File, string[] Args) ResolvePowerShell()
    {
        if (!OperatingSystem.IsWindows()) throw new ToolException("The powershell tool is only available on Windows.");
        var pwsh = FindOnPath("pwsh.exe") ?? FindOnPath("powershell.exe");
        if (pwsh is null) throw new ToolException("No PowerShell executable found. Install PowerShell or add powershell.exe/pwsh.exe to PATH.");
        return (pwsh, ["-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-Command"]);
    }

    private static string? FindOnPath(string exe)
    {
        var paths = Environment.GetEnvironmentVariable("PATH")?.Split(Path.PathSeparator) ?? [];
        foreach (var dir in paths)
        {
            var p = Path.Combine(dir, exe);
            if (File.Exists(p)) return p;
        }
        return null;
    }

    internal static Dictionary<string, string> BuildEnv(ToolContext ctx, string toolName)
    {
        var env = new Dictionary<string, string>();
        foreach (System.Collections.DictionaryEntry entry in Environment.GetEnvironmentVariables())
            env[entry.Key.ToString()!] = entry.Value?.ToString() ?? "";
        var binDir = Path.Combine(PiPaths.GetAgentDir(), "bin");
        var pathKey = env.Keys.FirstOrDefault(k => k.Equals("PATH", StringComparison.OrdinalIgnoreCase)) ?? "PATH";
        var current = env.GetValueOrDefault(pathKey) ?? "";
        var entries = current.Split(Path.PathSeparator).Where(x => x.Length > 0).ToList();
        if (!entries.Contains(binDir)) entries.Insert(0, binDir);
        env[pathKey] = string.Join(Path.PathSeparator, entries);
        foreach (var k in new[] { "PI_SESSION_ID", "PI_SESSION_FILE", "PI_PROVIDER", "PI_MODEL", "PI_REASONING_LEVEL" }) env.Remove(k);
        if (ctx.Session is not null)
        {
            env["PI_SESSION_ID"] = ctx.Session.SessionId;
            if (ctx.Session.SessionFile is not null) env["PI_SESSION_FILE"] = ctx.Session.SessionFile;
        }
        if (ctx.Model is not null)
        {
            env["PI_PROVIDER"] = ctx.Model.Provider;
            env["PI_MODEL"] = ctx.Model.Id;
        }
        if (!string.IsNullOrEmpty(ctx.ThinkingLevel)) env["PI_REASONING_LEVEL"] = ctx.ThinkingLevel;
        return env;
    }
}

internal sealed class OutputAccumulator
{
    public sealed record SnapshotResult(string Content, TruncationResult Truncation, string? FullOutputPath, string? FullOutputError);
    private readonly string _prefix;
    private readonly List<byte> _bytes = new();
    private string _tailText = "";
    private int _completedLines;
    private int _totalLines;
    private int _currentLineBytes;
    private bool _hasOpenLine;
    private bool _finished;
    private string? _tempPath;
    private string? _tempError;
    private FileStream? _tempFile;

    public OutputAccumulator(string prefix) { _prefix = prefix; }
    private readonly object _gate = new();
    public string FullText { get { lock (_gate) return Encoding.UTF8.GetString(_bytes.ToArray()); } }
    public int LastLineBytes { get { lock (_gate) return _currentLineBytes; } }

    public void Append(byte[] data)
    {
        lock (_gate)
        {
            _bytes.AddRange(data);
            AppendDecoded(Encoding.UTF8.GetString(data));
            if (_tempFile is not null) WriteTemp(data);
        }
    }

    private void AppendDecoded(string text)
    {
        if (text.Length == 0) return;
        _tailText += text;
        var bytes = PiJson.Utf8Bytes(text);
        var newlines = text.Count(c => c == '\n');
        var lastNewline = text.LastIndexOf('\n');
        if (newlines == 0)
        {
            _currentLineBytes += bytes;
            _hasOpenLine = true;
        }
        else
        {
            _completedLines += newlines;
            var tail = text[(lastNewline + 1)..];
            _currentLineBytes = PiJson.Utf8Bytes(tail);
            _hasOpenLine = tail.Length > 0;
        }
        _totalLines = _completedLines + (_hasOpenLine ? 1 : 0);
        // Keep rolling tail bounded (roughly 2x max bytes).
        var maxRolling = Truncate.DefaultMaxBytes * 2;
        if (PiJson.Utf8Bytes(_tailText) > maxRolling * 2)
        {
            var tb = Encoding.UTF8.GetBytes(_tailText);
            var start = Math.Max(0, tb.Length - maxRolling);
            while (start < tb.Length && (tb[start] & 0xc0) == 0x80) start++;
            _tailText = Encoding.UTF8.GetString(tb, start, tb.Length - start);
        }
    }

    public void Finish()
    {
        lock (_gate)
        {
            if (_finished) return;
            _finished = true;
            if (ShouldTemp()) EnsureTemp();
        }
    }

    public SnapshotResult Snapshot(bool persistIfTruncated)
    {
        lock (_gate)
        {
        var tailTruncation = Truncate.TruncateTail(_tailText);
        var totalBytes = _bytes.Count;
        var truncated = _totalLines > Truncate.DefaultMaxLines || totalBytes > Truncate.DefaultMaxBytes;
        var truncatedBy = truncated ? (tailTruncation.TruncatedBy ?? (totalBytes > Truncate.DefaultMaxBytes ? "bytes" : "lines")) : null;
        var truncation = tailTruncation with
        {
            Truncated = truncated,
            TruncatedBy = truncatedBy,
            TotalLines = _totalLines,
            TotalBytes = totalBytes,
            MaxLines = Truncate.DefaultMaxLines,
            MaxBytes = Truncate.DefaultMaxBytes,
        };
        if (persistIfTruncated && truncated) EnsureTemp();
        return new SnapshotResult(truncation.Content, truncation, _tempPath, _tempError);
        }
    }

    private bool ShouldTemp() => _bytes.Count > Truncate.DefaultMaxBytes || _totalLines > Truncate.DefaultMaxLines;

    private void EnsureTemp()
    {
        if (_tempFile is not null || _tempError is not null) return;
        try
        {
            _tempPath = Path.Combine(Path.GetTempPath(), $"{_prefix}-{PiJson.RandomHex(8)}.log");
            _tempFile = new FileStream(_tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.Read);
            // Unix mode 0600.
            if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(_tempPath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            WriteTemp(_bytes.ToArray());
        }
        catch (Exception e)
        {
            _tempError = e.Message;
            _tempPath = null;
        }
    }

    private void WriteTemp(byte[] data)
    {
        try { _tempFile?.Write(data); _tempFile?.Flush(); }
        catch (Exception e) { _tempError = e.Message; _tempPath = null; try { _tempFile?.Dispose(); } catch { } _tempFile = null; }
    }

    public Task CloseTempFile()
    {
        try { _tempFile?.Dispose(); } catch { }
        _tempFile = null;
        return Task.CompletedTask;
    }
}

internal static class MutationQueue
{
    private static readonly Dictionary<string, SemaphoreSlim> Locks = new();
    public static async Task<T> LockAsync<T>(string path, Func<Task<T>> action)
    {
        SemaphoreSlim sem;
        lock (Locks)
        {
            if (!Locks.TryGetValue(path, out sem!)) { sem = new SemaphoreSlim(1, 1); Locks[path] = sem; }
        }
        await sem.WaitAsync();
        try { return await action(); }
        finally { sem.Release(); }
    }
    public static async Task<T> LockAsync<T>(IEnumerable<string> paths, Func<Task<T>> action)
    {
        var ordered = paths.Distinct().OrderBy(x => x, StringComparer.Ordinal).ToList();
        var acquired = new List<SemaphoreSlim>();
        try
        {
            foreach (var path in ordered)
            {
                SemaphoreSlim sem;
                lock (Locks)
                {
                    if (!Locks.TryGetValue(path, out sem!)) { sem = new SemaphoreSlim(1, 1); Locks[path] = sem; }
                }
                await sem.WaitAsync();
                acquired.Add(sem);
            }
            return await action();
        }
        finally
        {
            for (var i = acquired.Count - 1; i >= 0; i--) acquired[i].Release();
        }
    }
}
