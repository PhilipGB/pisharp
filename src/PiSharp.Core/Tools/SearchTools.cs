using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using PiSharp.Core.Json;
using PiSharp.Core.Paths;
using PiSharp.Core.Util;

namespace PiSharp.Core.Tools;

public sealed class GrepTool : ITool
{
    public string Name => "grep";
    public JsonObject Declaration => ToolSchemas.Grep;
    public string? PromptSnippet => "Search file contents for patterns (respects .gitignore)";
    public IReadOnlyList<string> PromptGuidelines => [];

    public async Task<ToolResult> ExecuteAsync(string toolCallId, JsonObject args, ToolContext ctx, Func<JsonObject, Task>? onUpdate, CancellationToken ct)
    {
        if (ct.IsCancellationRequested) throw new ToolException("Operation aborted");
        var pattern = PiJson.Str(args, "pattern")!;
        var searchDir = PiJson.Str(args, "path");
        var glob = PiJson.Str(args, "glob");
        var ignoreCase = PiJson.Bool(args, "ignoreCase") ?? false;
        var literal = PiJson.Bool(args, "literal") ?? false;
        var context = PiJson.Double(args, "context");
        var limit = PiJson.Double(args, "limit");
        var candidates = PathCandidates.ReadCandidates(searchDir ?? ".", ctx.Cwd);
        var lookup = PathCandidates.FindExisting(candidates, PathCandidates.LocalExists, ct);
        var searchPath = lookup.Candidate.AbsolutePath;
        if (lookup.Error is not null || (!File.Exists(searchPath) && !Directory.Exists(searchPath)))
            throw new ToolException($"Path not found: {searchPath}");
        var isDirectory = Directory.Exists(searchPath);
        var contextValue = context is not null && context > 0 ? Math.Min((long)Math.Floor(context.Value), long.MaxValue) : 0;
        var effectiveLimit = Math.Max(1, (int)Math.Floor(limit ?? 100));
        string FormatPath(string filePath)
        {
            if (isDirectory)
            {
                var rel = Path.GetRelativePath(searchPath, Path.GetFullPath(Path.Combine(searchPath, filePath)));
                if (!string.IsNullOrEmpty(rel) && !rel.StartsWith("..")) return rel.Replace('\\', '/');
            }
            return Path.GetFileName(filePath);
        }
        var rg = FindOnPath("rg") ?? throw new ToolException("ripgrep (rg) is not available and could not be downloaded");
        var rgArgs = new List<string> { "--no-config", "--json", "--line-number", "--color=never", "--hidden" };
        if (ignoreCase) rgArgs.Add("--ignore-case");
        if (literal) rgArgs.Add("--fixed-strings");
        if (!string.IsNullOrEmpty(glob)) rgArgs.AddRange(["--glob", Regex.Replace(glob, @"^(!?)(?:\./)+", "$1")]);
        if (contextValue > 0) rgArgs.AddRange(["--context", contextValue.ToString()]);
        rgArgs.Add("--"); rgArgs.Add(pattern);
        rgArgs.Add(isDirectory ? "." : searchPath);

        var psi = new System.Diagnostics.ProcessStartInfo
        {
            FileName = rg,
            WorkingDirectory = isDirectory ? searchPath : ctx.Cwd,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        foreach (var a in rgArgs) psi.ArgumentList.Add(a);
        using var proc = System.Diagnostics.Process.Start(psi)!;
        using var abortReg = ct.Register(() => { try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); } catch { } });
        var stderrTask = proc.StandardError.ReadToEndAsync();
        var outputLines = new List<string>();
        var matchCount = 0;
        var matchLimitReached = false;
        var linesTruncated = false;
        var outputBytes = 0;
        var outputLineCount = 0;
        string? lastFile = null;
        var limitHit = false;
        long trailingContextEnd = 0;
        var done = false;
        void PushLine(string filePath, long lineNumber, string lineText, bool isMatch)
        {
            lastFile = filePath;
            var rel = FormatPath(filePath);
            var sanitized = Regex.Replace(lineText, @"\r?\n?$", "");
            var (truncatedText, wasTruncated) = Truncate.TruncateLine(sanitized);
            if (wasTruncated) linesTruncated = true;
            var line = isMatch ? $"{rel}:{lineNumber}: {truncatedText}" : $"{rel}-{lineNumber}- {truncatedText}";
            if (outputBytes - 1 <= Truncate.DefaultMaxBytes) outputLines.Add(line);
            outputBytes += PiJson.Utf8Bytes(line) + 1;
            outputLineCount++;
        }
        string? line;
        while ((line = await proc.StandardOutput.ReadLineAsync(ct)) is not null)
        {
            if (done || string.IsNullOrWhiteSpace(line)) continue;
            JsonObject? ev;
            try { ev = PiJson.Parse(line) as JsonObject; } catch { continue; }
            if (ev is null) continue;
            var type = PiJson.Str(ev, "type");
            var isMatch = type == "match";
            if (!isMatch && type != "context") continue;
            var data = PiJson.Obj(ev, "data");
            var filePath = DecodeRgText(PiJson.Obj(data, "path"));
            var lineNumber = PiJson.Long(data, "line_number");
            if (string.IsNullOrEmpty(filePath) || lineNumber is null) continue;
            var lineText = DecodeRgText(PiJson.Obj(data, "lines"));
            if (!limitHit)
            {
                PushLine(filePath, lineNumber.Value, lineText, isMatch);
                if (!isMatch) continue;
                matchCount++;
                if (matchCount >= effectiveLimit)
                {
                    limitHit = true;
                    trailingContextEnd = lineNumber.Value + contextValue;
                }
                continue;
            }
            var inWindow = filePath == lastFile && lineNumber.Value <= trailingContextEnd;
            if (inWindow) PushLine(filePath, lineNumber.Value, lineText, false);
            if (isMatch) matchLimitReached = true;
            if (matchLimitReached && !(inWindow && lineNumber.Value < trailingContextEnd))
            {
                done = true;
                try { if (!proc.HasExited) proc.Kill(); } catch { }
            }
        }
        try { await proc.WaitForExitAsync(ct); } catch { }
        var stderr = await stderrTask;
        if (ct.IsCancellationRequested) throw new ToolException("Operation aborted");
        if (done == false && matchCount == 0 && proc.ExitCode != 0 && proc.ExitCode != 1)
            throw new ToolException(string.IsNullOrWhiteSpace(stderr) ? $"ripgrep exited with code {proc.ExitCode}" : stderr.Trim());
        if (matchCount == 0)
            return new ToolResult { Content = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = "No matches found" }) };
        var rawOutput = string.Join("\n", outputLines);
        var truncation = Truncate.TruncateHead(rawOutput, maxLines: Truncate.JsMaxSafeInteger);
        truncation = truncation with { TotalLines = outputLineCount, TotalBytes = outputBytes - 1 };
        var output = truncation.Content;
        var details = new JsonObject();
        var notices = new List<string>();
        if (matchLimitReached)
        {
            notices.Add($"{effectiveLimit} matches limit reached. Use limit={effectiveLimit * 2} for more, or refine pattern");
            details["matchLimitReached"] = effectiveLimit;
        }
        if (truncation.Truncated)
        {
            notices.Add($"{Truncate.FormatSize(Truncate.DefaultMaxBytes)} limit reached");
            details["truncation"] = truncation.ToJson();
        }
        if (linesTruncated)
        {
            notices.Add($"Some lines truncated to {Truncate.GrepMaxLineLength} chars. Use read tool to see full lines");
            details["linesTruncated"] = true;
        }
        if (notices.Count > 0) output += $"\n\n[{string.Join(". ", notices)}]";
        return new ToolResult
        {
            Content = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = output }),
            Details = details.Count > 0 ? details : null,
        };
    }

    private static string DecodeRgText(JsonObject? data)
    {
        if (data is null) return "";
        var text = PiJson.Str(data, "text");
        if (text is not null) return text;
        var bytes = PiJson.Str(data, "bytes");
        if (bytes is not null) return Encoding.UTF8.GetString(Convert.FromBase64String(bytes));
        return "";
    }

    internal static string? FindOnPath(string name)
    {
        var paths = Environment.GetEnvironmentVariable("PATH")?.Split(Path.PathSeparator) ?? [];
        foreach (var dir in paths)
        {
            var p = Path.Combine(dir, name);
            if (File.Exists(p)) return p;
        }
        return null;
    }
}

public sealed class LsTool : ITool
{
    public string Name => "ls";
    public JsonObject Declaration => ToolSchemas.Ls;
    public string? PromptSnippet => "List directory contents";
    public IReadOnlyList<string> PromptGuidelines => [];

    public async Task<ToolResult> ExecuteAsync(string toolCallId, JsonObject args, ToolContext ctx, Func<JsonObject, Task>? onUpdate, CancellationToken ct)
    {
        if (ct.IsCancellationRequested) throw new ToolException("Operation aborted");
        var path = PiJson.Str(args, "path") ?? ".";
        var limit = PiJson.Double(args, "limit");
        var candidates = PathCandidates.ReadCandidates(path, ctx.Cwd);
        var lookup = PathCandidates.FindExisting(candidates, PathCandidates.LocalExists, ct);
        var dirPath = lookup.Candidate.AbsolutePath;
        if (lookup.Error is not null || (!File.Exists(dirPath) && !Directory.Exists(dirPath)))
            throw new ToolException($"Path not found: {dirPath}");
        if (!Directory.Exists(dirPath)) throw new ToolException($"Not a directory: {dirPath}");
        var effectiveLimit = Math.Max(1, (int)Math.Floor(limit ?? 500));
        var entries = Directory.EnumerateFileSystemEntries(dirPath).Select(Path.GetFileName).Where(x => x is not null).Cast<string>().ToList();
        entries.Sort((a, b) => string.Compare(a.ToLowerInvariant(), b.ToLowerInvariant(), System.Globalization.CultureInfo.GetCultureInfo("en-US"), System.Globalization.CompareOptions.None));
        var results = new List<string>();
        var limitReached = false;
        foreach (var entry in entries)
        {
            if (results.Count >= effectiveLimit) { limitReached = true; break; }
            var full = Path.Combine(dirPath, entry);
            try
            {
                var attrs = File.GetAttributes(full);
                results.Add(entry + (attrs.HasFlag(FileAttributes.Directory) ? "/" : ""));
            }
            catch { continue; }
        }
        if (results.Count == 0)
            return new ToolResult { Content = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = "(empty directory)" }) };
        var rawOutput = string.Join("\n", results);
        var truncation = Truncate.TruncateHead(rawOutput, maxLines: Truncate.JsMaxSafeInteger);
        var output = truncation.Content;
        var details = new JsonObject();
        var notices = new List<string>();
        if (limitReached)
        {
            notices.Add($"{effectiveLimit} entries limit reached. Use limit={effectiveLimit * 2} for more");
            details["entryLimitReached"] = effectiveLimit;
        }
        if (truncation.Truncated)
        {
            notices.Add($"{Truncate.FormatSize(Truncate.DefaultMaxBytes)} limit reached");
            details["truncation"] = truncation.ToJson();
        }
        if (notices.Count > 0) output += $"\n\n[{string.Join(". ", notices)}]";
        await Task.CompletedTask;
        return new ToolResult
        {
            Content = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = output }),
            Details = details.Count > 0 ? details : null,
        };
    }
}

public sealed class FindTool : ITool
{
    public string Name => "find";
    public JsonObject Declaration => ToolSchemas.Find;
    public string? PromptSnippet => "Find files by glob pattern (respects .gitignore)";
    public IReadOnlyList<string> PromptGuidelines => [];

    public async Task<ToolResult> ExecuteAsync(string toolCallId, JsonObject args, ToolContext ctx, Func<JsonObject, Task>? onUpdate, CancellationToken ct)
    {
        if (ct.IsCancellationRequested) throw new ToolException("Operation aborted");
        var pattern = PiJson.Str(args, "pattern")!;
        var searchDir = PiJson.Str(args, "path");
        var limit = PiJson.Double(args, "limit");
        var candidates = PathCandidates.ReadCandidates(searchDir ?? ".", ctx.Cwd);
        var lookup = PathCandidates.FindExisting(candidates, PathCandidates.LocalExists, ct);
        var searchPath = lookup.Error is not null ? candidates[0].AbsolutePath : lookup.Candidate.AbsolutePath;
        var effectiveLimit = Math.Max(1, (int)Math.Floor(limit ?? 1000));
        var fd = FindExecutable("fd") ?? FindExecutable("fdfind");
        List<string> results;
        if (fd is not null)
        {
            var argsList = new List<string> { "--color=never", "--hidden" };
            var insideGit = false;
            for (var cur = searchPath; ;)
            {
                if (PathCandidates.LocalExists(Path.Combine(cur, ".git"))) { insideGit = true; break; }
                var parent = Path.GetDirectoryName(cur);
                if (string.IsNullOrEmpty(parent) || parent == cur) break;
                cur = parent;
            }
            if (!insideGit) argsList.Add("--no-require-git");
            var effectivePattern = pattern.Replace("\\", "/");
            effectivePattern = Regex.Replace(effectivePattern, @"^(?:\./)+", "");
            var isPathPattern = effectivePattern.Contains('/');
            var ignoreCase = effectivePattern == effectivePattern.ToLowerInvariant();
            var isRelativePathPattern = isPathPattern && !Path.IsPathRooted(effectivePattern);
            argsList.AddRange(["--glob", "--max-results", (effectiveLimit + 1).ToString()]);
            if (isPathPattern) argsList.Add("--full-path");
            if (isRelativePathPattern)
            {
                var escapedRoot = Regex.Replace(searchPath.TrimEnd('/'), @"[\\*?\[\]{}]", m => "\\" + m.Value);
                effectivePattern = $"{escapedRoot}/{effectivePattern}";
                if (ignoreCase) argsList.Add("--ignore-case");
            }
            argsList.Add("--"); argsList.Add(effectivePattern); argsList.Add(searchPath);
            var psi = new System.Diagnostics.ProcessStartInfo { FileName = fd, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
            foreach (var a in argsList) psi.ArgumentList.Add(a);
            using var proc = System.Diagnostics.Process.Start(psi)!;
            using var abortReg = ct.Register(() => { try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); } catch { } });
            var stderrTask = proc.StandardError.ReadToEndAsync();
            var lines = new List<string>();
            string? l;
            while ((l = await proc.StandardOutput.ReadLineAsync(ct)) is not null)
            {
                l = l.TrimEnd('\r').Trim();
                if (l.Length == 0) continue;
                lines.Add(Relativize(l, searchPath));
            }
            await proc.WaitForExitAsync(ct);
            var err = await stderrTask;
            if (proc.ExitCode != 0 && lines.Count == 0)
                throw new ToolException(string.IsNullOrWhiteSpace(err) ? $"fd exited with code {proc.ExitCode}" : err.Trim());
            results = lines;
        }
        else
        {
            results = LocalGlob(searchPath, pattern);
        }
        var resultLimitReached = results.Count > effectiveLimit;
        var shown = results.Take(effectiveLimit).ToList();
        if (shown.Count == 0)
            return new ToolResult { Content = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = "No files found matching pattern" }) };
        var rawOutput = string.Join("\n", shown);
        var truncation = Truncate.TruncateHead(rawOutput, maxLines: Truncate.JsMaxSafeInteger);
        var output = truncation.Content;
        var details = new JsonObject();
        var notices = new List<string>();
        if (resultLimitReached)
        {
            notices.Add($"{effectiveLimit} results limit reached. Use limit={effectiveLimit * 2} for more, or refine pattern");
            details["resultLimitReached"] = effectiveLimit;
        }
        if (truncation.Truncated)
        {
            notices.Add($"{Truncate.FormatSize(Truncate.DefaultMaxBytes)} limit reached");
            details["truncation"] = truncation.ToJson();
        }
        if (notices.Count > 0) output += $"\n\n[{string.Join(". ", notices)}]";
        return new ToolResult
        {
            Content = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = output }),
            Details = details.Count > 0 ? details : null,
        };
    }

    private static string Relativize(string resultPath, string searchPath)
    {
        var hadTrailing = resultPath.EndsWith('/') || resultPath.EndsWith(Path.DirectorySeparatorChar);
        var relative = Path.IsPathRooted(resultPath) ? Path.GetRelativePath(searchPath, resultPath) : resultPath;
        var posix = relative.Replace('\\', '/');
        return hadTrailing && !posix.EndsWith('/') ? posix + "/" : posix;
    }

    private static string? FindExecutable(string name) => GrepTool.FindOnPath(name);

    private static List<string> LocalGlob(string searchPath, string pattern)
    {
        // Minimal fallback when fd is unavailable: walk non-hidden dirs honoring .gitignore poorly.
        var results = new List<string>();
        var normalized = pattern.Replace('\\', '/');
        var basenameOnly = !normalized.Contains('/');
        var regex = "^" + Regex.Escape(normalized).Replace("\\*\\*", ".*").Replace("\\*", "[^/]*").Replace("\\?", "[^/]") + "$";
        IEnumerable<string> all;
        try { all = Directory.EnumerateFileSystemEntries(searchPath, "*", SearchOption.AllDirectories); }
        catch { all = []; }
        foreach (var full in all)
        {
            var rel = Path.GetRelativePath(searchPath, full).Replace('\\', '/');
            if (rel.Split('/').Any(s => s == ".git" || s == "node_modules")) continue;
            var target = basenameOnly ? Path.GetFileName(rel) : rel;
            if (Regex.IsMatch(target, regex)) results.Add(rel);
        }
        results.Sort(StringComparer.Ordinal);
        return results;
    }
}
