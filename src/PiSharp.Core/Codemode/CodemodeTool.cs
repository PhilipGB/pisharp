using System.Diagnostics;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using PiSharp.Core.Config;
using PiSharp.Core.Extensions;
using PiSharp.Core.Json;
using PiSharp.Core.Session;
using PiSharp.Core.Models;
using PiSharp.Core.Providers;
using PiSharp.Core.Tools;
using PiSharp.Core.Util;

namespace PiSharp.Core.Codemode;

public static class CodemodeNames
{
    public static string Identifier(string name)
    {
        var sb = new StringBuilder();
        var first = true;
        foreach (var ch in name)
        {
            var valid = first ? Regex.IsMatch(ch.ToString(), "^[A-Za-z_$]$") : Regex.IsMatch(ch.ToString(), "^[A-Za-z0-9_$]$");
            sb.Append(valid ? ch : '_');
            first = false;
        }
        return sb.Length == 0 ? "_" : sb.ToString();
    }

    public static string Comparable(string name) => Regex.Replace(name.ToLowerInvariant(), "[^a-z0-9]", "");
}

public sealed class CodemodeSourceOptions
{
    public int? MaxOutputTokens { get; init; }
    public int? TimeoutMs { get; init; }
}

public sealed class CodemodeTool : ITool
{
    private const string DescriptionBody = "Run JavaScript in a sandbox: the input is the raw body of an async function (not JSON, no code fence). Tools are `await tools.<name>(args)`: the tools you are offered, and the tools and namespaces in the `codemode` section. Calls resolve to JSON values, or text for tools without an output type, and reject on failure, unless a tool with an output type resolves with a value reporting it (check its fields). Only what you `return` or `text()` comes back, so filter, join and count inside the script.\nBefore first use, `return await api(...)` shows APIs: a namespace (signatures, or its tool names when it is large), tools by name (with their whole documentation), or `{ query: \"what you want to do\", namespace? }` to search. Ask for everything you need in one call; \"…\" marks text cut short.\nAlso: `console.log()`, `image(dataUrlOrImageBlock)`, `exit()`, `store(key, value)`/`load(key)` across calls, an optional first line `// @options: {\"max_output_tokens\": 10000, \"timeout_ms\": 60000}`.\n`models`: classifiers and image generation, described in the same file. When a script does not work as described: {DOCS}.";

    private readonly string _description;
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<int, SemaphoreSlim> Admission = new();

    public CodemodeTool()
    {
        var docs = Path.Combine(AuthGuidance.GetDocsPath(), "codemode.md");
        _description = DescriptionBody.Replace("{DOCS}", docs);
    }

    public string Name => "codemode";
    public string? Label => "codemode";
    public string? PromptSnippet => "Run JavaScript that calls other tools";
    public IReadOnlyList<string> PromptGuidelines => new[] { "Use codemode to batch independent tool calls (Promise.allSettled), chain them, or filter large output, instead of many separate calls." };
    public string Exposure => "model-only";
    public bool DefaultActive => false;

    public JsonObject Declaration => new()
    {
        ["name"] = Name,
        ["description"] = _description,
        ["parameters"] = new JsonObject
        {
            ["type"] = "object",
            ["required"] = new JsonArray("code"),
            ["properties"] = new JsonObject
            {
                ["code"] = new JsonObject { ["type"] = "string", ["description"] = "Raw JavaScript source." },
            },
        },
        ["constrainedSampling"] = new JsonObject
        {
            ["type"] = "grammar",
            ["variants"] = new JsonObject
            {
                ["openai_lark"] = "\nstart: options_source | plain_source\noptions_source: OPTIONS_LINE NEWLINE SOURCE\nplain_source: SOURCE\n\nOPTIONS_LINE: /[ \\t]*\\/\\/ @options:[^\\r\\n]*/\nNEWLINE: /\\r?\\n/\nSOURCE: /[\\s\\S]+/\n",
            },
        },
    };

    private static (string Code, CodemodeSourceOptions Options) ParseSource(string input)
    {
        if (string.IsNullOrWhiteSpace(input))
            throw new ToolException("Expected JavaScript source text (non-empty). Provide JS only, optionally with a first line `// @options: {\"max_output_tokens\": 1000}`.");
        const string prefix = "// @options:";
        var lines = input.Split('\n');
        for (var i = 1; i < lines.Length; i++)
            if (lines[i].TrimStart().StartsWith(prefix, StringComparison.Ordinal))
                throw new ToolException($"The {prefix} line must be the first line of the input; found one on line {i + 1}");
        var newline = input.IndexOf('\n');
        var firstLine = lines[0].TrimEnd('\r');
        var trimmed = firstLine.TrimStart();
        if (!trimmed.StartsWith(prefix, StringComparison.Ordinal)) return (input, new CodemodeSourceOptions());
        var code = newline == -1 ? "" : input[(newline + 1)..];
        if (string.IsNullOrWhiteSpace(code))
            throw new ToolException("The @options line must be followed by JavaScript source on subsequent lines");
        var directive = trimmed[prefix.Length..].Trim();
        if (directive.Length == 0)
            throw new ToolException("@options must be a JSON object with supported fields `max_output_tokens` and `timeout_ms`");
        JsonNode? parsed;
        try { parsed = PiJson.Parse(directive); }
        catch (Exception ex) { throw new ToolException($"@options must be valid JSON with supported fields `max_output_tokens` and `timeout_ms`: {ex.Message}"); }
        if (parsed is not JsonObject obj)
            throw new ToolException("@options must be a JSON object with supported fields `max_output_tokens` and `timeout_ms`");
        int? maxOut = null, timeout = null;
        foreach (var (key, value) in obj)
        {
            if (key is not ("max_output_tokens" or "timeout_ms"))
                throw new ToolException($"@options only supports `max_output_tokens` and `timeout_ms`; got `{key}`");
            long? l = value is JsonValue v && v.TryGetValue<long>(out var lv) ? lv :
                value is JsonValue dv && dv.TryGetValue<double>(out var d) && Math.Floor(d) == d && d >= 0 && d <= long.MaxValue ? (long)d : null;
            if (key == "max_output_tokens")
            {
                if (l is null || l < 0) throw new ToolException("@options field `max_output_tokens` must be a non-negative safe integer");
                maxOut = (int)Math.Min(l.Value, int.MaxValue);
            }
            else
            {
                if (l is null || l <= 0 || l > 2147483647) throw new ToolException("@options field `timeout_ms` must be a positive integer up to 2147483647");
                timeout = (int)l.Value;
            }
        }
        return (code, new CodemodeSourceOptions { MaxOutputTokens = maxOut, TimeoutMs = timeout });
    }

    private static string RunnerPath()
    {
        var dir = Path.Combine(Path.GetTempPath(), "pisharp-codemode");
        Directory.CreateDirectory(dir);
        using var sha = System.Security.Cryptography.SHA256.Create();
        var hash = Convert.ToHexString(sha.ComputeHash(Encoding.UTF8.GetBytes(CodemodeRunnerSource.Source))).ToLowerInvariant()[..16];
        var path = Path.Combine(dir, $"runner-{hash}.mjs");
        if (!File.Exists(path)) File.WriteAllText(path, CodemodeRunnerSource.Source, new UTF8Encoding(false));
        return path;
    }

    public async Task<ToolResult> ExecuteAsync(string toolCallId, JsonObject args, ToolContext ctx, Func<JsonObject, Task>? onUpdate, CancellationToken ct)
    {
        var script = PiJson.Str(args, "code") ?? "";
        var (code, options) = ParseSource(script);
        var session = ctx.AgentSession ?? throw new ToolException("codemode requires a session");
        var callable = session.GetNestedCallableTools();
        var toolsArray = new JsonArray();
        var callableById = new Dictionary<string, ITool>(StringComparer.Ordinal);
        foreach (var tool in callable)
        {
            callableById[tool.Name] = tool;
            var guidelines = tool.PromptGuidelines.Count > 0 ? "\n\n" + string.Join("\n", tool.PromptGuidelines.Where(g => !string.IsNullOrWhiteSpace(g)).Select(g => "- " + g.Trim())) : "";
            var description = (tool.Declaration["description"]?.GetValue<string>() ?? "").Trim() + guidelines;
            toolsArray.Add(new JsonObject
            {
                ["name"] = tool.Name,
                ["jsName"] = CodemodeNames.Identifier(tool.Name),
                ["description"] = description,
                ["outputSchema"] = tool is ExtensionTool et && et.Metadata.OutputSchema is { } os ? os.DeepClone() :
                    tool.Declaration["outputSchema"]?.DeepClone(),
            });
        }
        var modelsArray = new JsonArray();
        foreach (var model in session.ModelRuntime.GetAllModels())
        {
            var mj = model.ToCatalogJson();
            mj.Remove("headers");
            mj["type"] = model.Type;
            modelsArray.Add(mj);
        }
        var maxWorkersEnv = Environment.GetEnvironmentVariable("PI_CODEMODE_MAX_WORKERS");
        var maxWorkers = int.TryParse(maxWorkersEnv, out var mw) && mw > 0 ? mw : 2;
        var admission = Admission.GetOrAdd(maxWorkers, n => new SemaphoreSlim(n, n));
        var waitDeadline = options.TimeoutMs ?? 60000;
        var acquired = false;
        try { acquired = await admission.WaitAsync(Math.Min(waitDeadline, 60000), ct).ConfigureAwait(false); }
        catch (OperationCanceledException) { }
        if (!acquired)
        {
            var reason = ct.IsCancellationRequested ? "Script aborted: Request was aborted" : $"Script timed out: Execution timed out after {options.TimeoutMs} ms while waiting for a free codemode worker";
            return BuildResult(false, new JsonArray(), null, reason, new JsonObject { ["calls"] = new JsonArray() }, 0, options);
        }
        try
        {
        var store = session.ReadCodemodeStore();
        var calls = new List<JsonObject>();
        var callsLock = new object();
        var details = new JsonObject { ["calls"] = new JsonArray() };
        if (onUpdate is not null) await onUpdate(new JsonObject { ["content"] = new JsonArray(), ["details"] = details.DeepClone() }).ConfigureAwait(false);

        var psi = new ProcessStartInfo
        {
            FileName = "node",
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            StandardOutputEncoding = new UTF8Encoding(false),
            StandardErrorEncoding = new UTF8Encoding(false),
        };
        psi.ArgumentList.Add(RunnerPath());
        psi.Environment["NODE_NO_WARNINGS"] = "1";
        using var proc = Process.Start(psi) ?? throw new ToolException("Failed to start codemode sandbox");
        var sendLock = new object();
        void Send(JsonObject msg)
        {
            lock (sendLock)
            {
                proc.StandardInput.WriteLine(PiJson.Stringify(msg));
                proc.StandardInput.Flush();
            }
        }
        var done = new TaskCompletionSource<JsonObject>(TaskCreationOptions.RunContinuationsAsynchronously);
        var output = new JsonArray();
        var writes = new JsonArray();
        var stderrBuilder = new StringBuilder();
        _ = Task.Run(async () =>
        {
            try
            {
                var buf = new char[1024];
                while (true) { var n = await proc.StandardError.ReadAsync(buf, 0, buf.Length); if (n <= 0) break; lock (stderrBuilder) stderrBuilder.Append(buf, 0, n); }
            }
            catch { }
        });
        var readLoop = Task.Run(async () =>
        {
            try
            {
                while (true)
                {
                    var line = await proc.StandardOutput.ReadLineAsync();
                    if (line is null) break;
                    if (string.IsNullOrWhiteSpace(line)) continue;
                    JsonObject? msg;
                    try { msg = PiJson.Parse(line) as JsonObject; } catch { continue; }
                    if (msg is null) continue;
                    var type = PiJson.Str(msg, "type");
                    if (type == "call")
                    {
                        var id = PiJson.Long(msg, "id") ?? 0;
                        var name = PiJson.Str(msg, "name") ?? "";
                        var callArgs = PiJson.Obj(msg, "args") ?? new JsonObject();
                        var record = new JsonObject
                        {
                            ["id"] = $"{toolCallId}/?",
                            ["name"] = name,
                            ["args"] = PiJson.Stringify(callArgs).Length > 200 ? PiJson.Stringify(callArgs)[..197] + "..." : PiJson.Stringify(callArgs),
                            ["status"] = "running",
                        };
                        lock (callsLock) calls.Add(record);
                        if (onUpdate is not null) await onUpdate(new JsonObject { ["content"] = new JsonArray(), ["details"] = SnapshotDetails(calls, callsLock) }).ConfigureAwait(false);
                        _ = Task.Run(async () =>
                        {
                            var rowStarted = Stopwatch.StartNew();
                            var outcome = await session.ExecuteNestedToolJsonAsync(toolCallId, name, callArgs, ct, async partial =>
                            {
                                if (onUpdate is not null) await onUpdate(new JsonObject { ["content"] = new JsonArray(), ["details"] = SnapshotDetails(calls, callsLock) }).ConfigureAwait(false);
                            }).ConfigureAwait(false);
                            var isError = PiJson.Bool(outcome, "isError") == true;
                            var toolCall = PiJson.Obj(outcome, "toolCall");
                            var result = PiJson.Obj(outcome, "result") ?? new JsonObject();
                            lock (callsLock)
                            {
                                record["id"] = PiJson.Str(toolCall, "id") ?? $"{toolCallId}/?";
                                record["durationMs"] = Math.Round(rowStarted.Elapsed.TotalMilliseconds);
                                record["status"] = isError ? (ct.IsCancellationRequested ? "cancelled" : "error") : "ok";
                                var text = string.Join("\n", (PiJson.Arr(result, "content") ?? new JsonArray()).OfType<JsonObject>().Where(b => PiJson.Str(b, "type") == "text").Select(b => PiJson.Str(b, "text") ?? ""));
                                if (isError)
                                {
                                    var errText = text.Length > 0 ? text : $"Tool \"{name}\" failed";
                                    record["error"] = errText.Length > 500 ? errText[..500] : errText;
                                }
                            }
                            if (onUpdate is not null) await onUpdate(new JsonObject { ["content"] = new JsonArray(), ["details"] = SnapshotDetails(calls, callsLock) }).ConfigureAwait(false);
                            var hasOutputSchema = callableById.TryGetValue(name, out var toolObj) && (toolObj is ExtensionTool et && et.Metadata.OutputSchema is not null || toolObj!.Declaration["outputSchema"] is not null);
                            var resultStructured = result["structuredContent"];
                            if (!isError && hasOutputSchema && resultStructured is not null)
                                Send(new JsonObject { ["type"] = "toolResult", ["id"] = id, ["ok"] = true, ["valueJson"] = PiJson.Stringify(resultStructured) });
                            else
                            {
                                var text = string.Join("\n", (PiJson.Arr(result, "content") ?? new JsonArray()).OfType<JsonObject>().Where(b => PiJson.Str(b, "type") == "text").Select(b => PiJson.Str(b, "text") ?? ""));
                                if (isError) Send(new JsonObject { ["type"] = "toolResult", ["id"] = id, ["ok"] = false, ["error"] = text.Length > 0 ? text : $"Tool \"{name}\" failed" });
                                else Send(new JsonObject { ["type"] = "toolResult", ["id"] = id, ["ok"] = true, ["text"] = text });
                            }
                        });
                    }
                    else if (type == "modelCall")
                    {
                        var callId = PiJson.Long(msg, "id") ?? 0;
                        var kind = PiJson.Str(msg, "kind") ?? "";
                        var provider = PiJson.Str(msg, "provider") ?? "";
                        var modelId = PiJson.Str(msg, "modelId") ?? "";
                        var context = PiJson.Obj(msg, "context") ?? new JsonObject();
                        var modelOptions = PiJson.Obj(msg, "options");
                        _ = Task.Run(async () =>
                        {
                            try
                            {
                                JsonObject result;
                                var model = session.ModelRuntime.GetModelOfType(kind == "image" ? "image" : "classifier", provider, modelId);
                                if (model is null) result = new JsonObject { ["stopReason"] = "error", ["errorMessage"] = $"Unknown model {provider}/{modelId}" };
                                else if (kind == "image")
                                {
                                    var opts = new ImageRequestOptions();
                                    if (modelOptions is not null)
                                    {
                                        if (PiJson.Str(modelOptions, "aspectRatio") is { } ar) opts.AspectRatio = ar;
                                        if (PiJson.Str(modelOptions, "size") is { } sz) opts.Size = sz;
                                    }
                                    result = await session.ModelRuntime.GenerateImagesAsync(model, context, opts).ConfigureAwait(false);
                                }
                                else result = await session.ModelRuntime.ClassifyAsync(model, context).ConfigureAwait(false);
                                Send(new JsonObject { ["type"] = "modelResult", ["id"] = callId, ["ok"] = true, ["resultJson"] = PiJson.Stringify(result) });
                            }
                            catch (Exception ex)
                            {
                                Send(new JsonObject { ["type"] = "modelResult", ["id"] = callId, ["ok"] = false, ["error"] = ex.Message });
                            }
                        });
                    }
                    else if (type == "done")
                    {
                        done.TrySetResult(msg);
                        break;
                    }
                }
            }
            catch (Exception ex) { done.TrySetException(ex); }
        });
        Send(new JsonObject
        {
            ["type"] = "start",
            ["code"] = code,
            ["tools"] = toolsArray,
            ["store"] = store,
            ["models"] = modelsArray,
            ["pending"] = new JsonArray(),
            ["options"] = new JsonObject { ["maxOutputTokens"] = options.MaxOutputTokens, ["timeoutMs"] = options.TimeoutMs },
        });
        JsonObject doneMsg;
        try
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct);
            if (options.TimeoutMs is { } tms) linked.CancelAfter(tms);
            try
            {
                doneMsg = await done.Task.WaitAsync(linked.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); } catch { }
                var timedOut = !ct.IsCancellationRequested && options.TimeoutMs is not null;
                var errKind = timedOut ? $"Script timed out: Execution timed out after {options.TimeoutMs} ms" : "Script aborted: Request was aborted";
                var failedOutput = new JsonArray();
                foreach (var item in output.OfType<JsonObject>().Where(i => PiJson.Str(i, "type") == "text").Select(i => new JsonObject { ["type"] = "text", ["text"] = PiJson.Str(i, "text") ?? "" }))
                    failedOutput.Add(item);
                return BuildResult(false, failedOutput, null, errKind, SnapshotDetails(calls, callsLock), 0, options);
            }
        }
        finally
        {
            try { if (!proc.HasExited) { proc.StandardInput.Close(); proc.WaitForExit(1000); if (!proc.HasExited) proc.Kill(entireProcessTree: true); } } catch { }
        }
        var ok = PiJson.Bool(doneMsg, "ok") == true;
        foreach (var item in PiJson.Arr(doneMsg, "output")?.OfType<JsonObject>() ?? []) output.Add(item.DeepClone());
        if (PiJson.Arr(doneMsg, "writes") is { } writeArr) foreach (var w in writeArr) writes.Add(w?.DeepClone());
        string? valueText = PiJson.Str(doneMsg, "valueText");
        string? errorJson = doneMsg["error"] is JsonObject e ? PiJson.Stringify(e) : null;
        if (ok && writes.Count > 0)
        {
            var set = new JsonObject();
            var del = new JsonArray();
            foreach (var w in writes.OfType<JsonArray>())
            {
                var key = w.Count > 0 && w[0] is JsonValue kv && kv.TryGetValue<string>(out var ks) ? ks : null;
                if (key is null) continue;
                if (w.Count > 1)
                {
                    var raw = w[1] is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;
                    if (raw is not null)
                    {
                        try { set[key] = PiJson.Parse(raw); } catch { set[key] = raw; }
                    }
                }
                else del.Add(key);
            }
            session.AppendCodemodeStoreEntry(set, del);
        }
        return BuildResult(ok, output, valueText, errorJson, SnapshotDetails(calls, callsLock), 0, options);
        }
        finally { admission.Release(); }
    }

    private static JsonObject SnapshotDetails(List<JsonObject> calls, object gate)
    {
        var arr = new JsonArray();
        lock (gate) foreach (var c in calls) arr.Add(c.DeepClone());
        return new JsonObject { ["calls"] = arr };
    }

    private static string WriteOutputFile(string extension, byte[] bytes)
    {
        var dir = Path.GetTempPath();
        for (var attempt = 0; attempt < 100; attempt++)
        {
            var random = Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(8)).ToLowerInvariant();
            var path = Path.Combine(dir, $"pi-codemode-{random}.{extension}");
            try
            {
                using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                stream.Write(bytes, 0, bytes.Length);
                if (!OperatingSystem.IsWindows())
                    File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
                return path;
            }
            catch (IOException) when (attempt < 99) { }
        }
        throw new IOException("could not create output file");
    }

    private static readonly Dictionary<string, string> ImageExtensions = new()
    {
        ["image/png"] = ".png",
        ["image/jpeg"] = ".jpg",
        ["image/gif"] = ".gif",
        ["image/webp"] = ".webp",
    };

    private static JsonArray SaveImages(JsonArray items)
    {
        var labels = new Dictionary<string, string>(StringComparer.Ordinal);
        var result = new JsonArray();
        foreach (var node in items)
        {
            if (node is not JsonObject item) continue;
            if (PiJson.Str(item, "type") != "image")
            {
                result.Add(item.DeepClone());
                continue;
            }
            var data = PiJson.Str(item, "data") ?? "";
            var mime = PiJson.Str(item, "mimeType") ?? "";
            if (!labels.TryGetValue(data, out var label))
            {
                var bytes = Convert.FromBase64String(data);
                var kind = $"{mime}, {Truncate.FormatSize(bytes.Length)}";
                if (ImageExtensions.TryGetValue(mime, out var ext))
                {
                    try
                    {
                        var path = WriteOutputFile(ext.TrimStart('.'), bytes);
                        label = $"[Image saved to {path} ({kind})]";
                    }
                    catch (Exception ex)
                    {
                        label = $"[Image ({kind}) could not be saved: {ex.Message}]";
                    }
                }
                else label = $"[Image ({kind}) could not be saved: No file extension for image type {mime}]";
                labels[data] = label;
            }
            result.Add(new JsonObject { ["type"] = "text", ["text"] = label });
            result.Add(item.DeepClone());
        }
        return result;
    }

    private static ToolResult BuildResult(bool ok, JsonArray output, string? valueText, string? errorJson, JsonObject details, double wallSeconds, CodemodeSourceOptions options)
    {
        if (ok && valueText is not null)
            output.Add(new JsonObject { ["type"] = "text", ["text"] = valueText, ["console"] = false });
        var items = FormatOutput(output);
        if (!ok)
        {
            var errorText = "Script error:\n";
            if (errorJson is not null)
            {
                try
                {
                    var err = PiJson.Parse(errorJson) as JsonObject;
                    var stack = PiJson.Str(err, "stack");
                    var name = PiJson.Str(err, "name");
                    var message = PiJson.Str(err, "message");
                    errorText += stack ?? $"{name ?? "Error"}: {message ?? ""}";
                }
                catch { errorText += errorJson; }
            }
            else errorText += "Error";
            errorText += "\n\n" + (PiJson.Arr(details, "calls")?.Count > 0
                ? "Tool calls made before the failure (they are not undone): " + string.Join(", ", (PiJson.Arr(details, "calls")!).OfType<JsonObject>().Select(c => $"{PiJson.Str(c, "name")} ({PiJson.Str(c, "status")})"))
                : "No tool calls were made.");
            items.Add(new JsonObject { ["type"] = "text", ["text"] = errorText });
        }
        var joined = JoinAdjacentText(items);
        var maxTokens = options.MaxOutputTokens ?? 10000;
        var combinedTexts = joined.OfType<JsonObject>().Where(i => PiJson.Str(i, "type") == "text").Select(i => PiJson.Str(i, "text") ?? "").ToList();
        var combined = string.Join("\n", combinedTexts);
        string? fullOutputPath = null;
        if (combinedTexts.Count > 0 && combined.Length > maxTokens * 4)
        {
            var budget = maxTokens * 4;
            var headChars = budget / 2; var tailChars = budget - headChars;
            var removed = combined.Length - headChars - tailChars;
            var head = combined[..headChars];
            var tail = combined[^tailChars..];
            var text = $"Warning: truncated output (original token count: {(int)Math.Ceiling(combined.Length / 4.0)})\nTotal output lines: {combined.Split('\n').Length}\n\n{head}…{(int)Math.Ceiling(removed / 4.0)} tokens truncated…{tail}";
            try
            {
                fullOutputPath = WriteOutputFile("txt", Encoding.UTF8.GetBytes(combined));
                text += $"\n\n[Full output: {fullOutputPath} (read with offset/limit)]";
            }
            catch (Exception ex) { text += $"\n\n[Could not save the full output: {ex.Message}]"; }
            var next = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = text });
            foreach (var img in joined.OfType<JsonObject>().Where(i => PiJson.Str(i, "type") == "image")) next.Add(img.DeepClone());
            joined = JoinAdjacentText(next);
        }
        joined = SaveImages(joined);
        joined = JoinAdjacentText(joined);
        if (fullOutputPath is not null) details["fullOutputPath"] = fullOutputPath;
        var content = new JsonArray();
        content.Add(new JsonObject { ["type"] = "text", ["text"] = $"{(ok ? "Script completed" : "Script failed")}\nWall time {wallSeconds:0.0} seconds\nOutput:\n" });
        foreach (var item in joined.OfType<JsonObject>()) content.Add(item.DeepClone());
        return new ToolResult
        {
            Content = content,
            Details = details,
            IsError = !ok,
            ExplicitIsError = !ok,
        };
    }

    private static JsonArray FormatOutput(JsonArray output)
    {
        var total = output.OfType<JsonObject>().Count(i => PiJson.Str(i, "type") == "text" && PiJson.Bool(i, "console") != true);
        var items = new List<JsonObject>();
        var consoleLines = new List<string>();
        var index = 0;
        foreach (var item in output.OfType<JsonObject>())
        {
            var type = PiJson.Str(item, "type");
            if (type == "image") items.Add((JsonObject)item.DeepClone());
            else if (PiJson.Bool(item, "console") == true) consoleLines.Add(PiJson.Str(item, "text") ?? "");
            else
            {
                index++;
                var text = PiJson.Str(item, "text") ?? "";
                items.Add(new JsonObject { ["type"] = "text", ["text"] = total > 1 ? $"==> text {index}/{total} <==\n{text}" : text });
            }
        }
        if (consoleLines.Count > 0)
            items.Add(new JsonObject { ["type"] = "text", ["text"] = $"<console_output>\n{string.Join("\n", consoleLines)}\n</console_output>" });
        return new JsonArray(items.Select(i => (JsonNode?)i).ToArray());
    }

    private static JsonArray JoinAdjacentText(JsonArray items)
    {
        var joined = new JsonArray();
        var parts = new StringBuilder();
        var lastPart = "";
        void Flush()
        {
            if (parts.Length > 0) { joined.Add(new JsonObject { ["type"] = "text", ["text"] = parts.ToString() }); parts.Clear(); }
            lastPart = "";
        }
        foreach (var node in items)
        {
            if (node is not JsonObject item) continue;
            if (PiJson.Str(item, "type") != "text") { Flush(); joined.Add(item.DeepClone()); continue; }
            var text = PiJson.Str(item, "text") ?? "";
            if (lastPart != "" && !lastPart.EndsWith('\n')) { parts.Append('\n'); lastPart = "\n"; }
            parts.Append(text);
            if (text != "") lastPart = text;
        }
        Flush();
        return joined;
    }
}

internal static class CodemodeRunnerSource
{
    public const string Source = """
import vm from "node:vm";
import readline from "node:readline";

const rl = readline.createInterface({ input: process.stdin, crlfDelay: Infinity });
const pendingCalls = new Map();
let started = false;
const pendingModels = new Map();

function send(obj) { process.stdout.write(JSON.stringify(obj) + "\n"); }

function formatError(error) {
  if (error instanceof Error) {
    return { name: String(error.name), message: String(error.message), stack: typeof error.stack === "string" ? error.stack.split("\n").filter(l => !l.includes("codemode-runner")).join("\n") : undefined };
  }
  return { message: String(error) };
}

function valueText(value) {
  if (typeof value === "string") return value;
  if (value === undefined) return undefined;
  try { const j = JSON.stringify(value); return j === undefined ? String(value) : j; } catch { return String(value); }
}

rl.on("line", (line) => {
  let msg;
  try { msg = JSON.parse(line); } catch { return; }
  if (msg.type === "modelResult") {
    const p = pendingModels.get(msg.id);
    if (!p) return;
    pendingModels.delete(msg.id);
    if (msg.ok) { try { p.resolve(JSON.parse(msg.resultJson)); } catch { p.resolve({}); } }
    else p.reject(new Error(msg.error ?? "Model call failed"));
    return;
  }
  if (msg.type === "toolResult") {
    const p = pendingCalls.get(msg.id);
    if (!p) return;
    pendingCalls.delete(msg.id);
    if (msg.ok) {
      if (msg.valueJson !== undefined) {
        try { p.resolve(JSON.parse(msg.valueJson)); } catch { p.resolve(msg.valueJson); }
      } else p.resolve(msg.text ?? "");
    } else p.reject(new Error(msg.error ?? "Tool failed"));
    return;
  }
  if (msg.type === "start" && !started) { started = true; runScript(msg); }
});

async function runScript(cfg) {
  const output = [];
  const writes = new Map();
  const stored = new Map(Object.entries(cfg.store ?? {}));
  const EXIT = Object.freeze({ __exit: true });
  let nextId = 1;
  const allTools = [];
  const tools = Object.create(null);
  for (const t of cfg.tools ?? []) {
    const fn = (arg) => new Promise((resolve, reject) => {
      const id = nextId++;
      pendingCalls.set(id, { resolve, reject });
      send({ type: "call", id, name: t.name, args: arg === undefined ? undefined : arg });
    });
    if (!(t.jsName in tools)) { tools[t.jsName] = fn; allTools.push(Object.freeze({ name: t.jsName, description: t.description ?? "" })); }
    if (!(t.name in tools)) tools[t.name] = fn;
  }
  const outputText = (value) => {
    if (value === undefined || value === null || (typeof value !== "object" && typeof value !== "function")) return String(value);
    try { const j = JSON.stringify(value); return j === undefined ? String(value) : j; } catch { return String(value); }
  };
  const emitOutput = (kind, data, extra = {}) => {
    output.push({ type: kind, ...extra, text: data });
  };
  let modelCallSeq = 0;
  const callModel = (kind, provider, modelId, context, options) => new Promise((resolve, reject) => {
    const id = ++modelCallSeq;
    pendingModels.set(id, { resolve, reject });
    send({ type: "modelCall", id, kind, provider, modelId, context, options });
  });
  const modelCatalog = cfg.models ?? [];
  const modelsObj = Object.freeze({
    getModelsOfType: (type, provider) => {
      if (!["chat", "image", "classifier"].includes(type)) throw new Error(`Unknown model type ${JSON.stringify(type)}. Use "chat", "image", or "classifier".`);
      if (provider !== undefined && provider !== null && typeof provider !== "string") throw new Error("provider must be a string");
      return modelCatalog.filter(m => m.type === type && (provider == null || m.provider === provider)).map(m => JSON.parse(JSON.stringify(m)));
    },
    getAvailableOfType: async (type, provider) => {
      if (!["chat", "image", "classifier"].includes(type)) throw new Error(`Unknown model type ${JSON.stringify(type)}. Use "chat", "image", or "classifier".`);
      if (provider !== undefined && provider !== null && typeof provider !== "string") throw new Error("provider must be a string");
      return modelCatalog.filter(m => m.type === type && (provider == null || m.provider === provider)).map(m => JSON.parse(JSON.stringify(m)));
    },
    getModelOfType: (type, provider, id) => {
      if (!["chat", "image", "classifier"].includes(type)) throw new Error(`Unknown model type ${JSON.stringify(type)}. Use "chat", "image", or "classifier".`);
      if (typeof provider !== "string" || typeof id !== "string") throw new Error("models.getModelOfType(type, provider, id) expects three strings");
      const m = modelCatalog.find(m => m.type === type && m.provider === provider && m.id === id);
      return m ? JSON.parse(JSON.stringify(m)) : undefined;
    },
    classify: (model, context) => {
      if (!model || typeof model.provider !== "string" || typeof model.id !== "string") throw new Error("models.classify() expects a classifier model as its first argument");
      return callModel("classifier", model.provider, model.id, context, undefined);
    },
    generateImages: (model, context, options) => {
      if (!model || typeof model.provider !== "string" || typeof model.id !== "string") throw new Error("models.generateImages() expects an image model as its first argument");
      return callModel("image", model.provider, model.id, context, options);
    },
  });
  const ctx = vm.createContext({
    models: modelsObj,
    tools: Object.freeze(tools),
    ALL_TOOLS: Object.freeze(allTools),
    console: Object.freeze(Object.fromEntries(["log", "info", "warn", "error", "debug"].map(level => [level, (...args) => emitOutput("text", args.map(v => typeof v === "string" ? v : valueText(v) ?? String(v)).join(" "), { console: true })]))),
    text: (value) => emitOutput("text", outputText(value)),
    image: (value) => {
      let url = value;
      if (value && typeof value === "object") {
        if (typeof value.image_url === "string") url = value.image_url;
        else if (value.type === "image" && typeof value.data === "string") url = value.data.startsWith("data:") ? value.data : "data:;base64," + value.data;
      }
      if (typeof url !== "string" || !url.startsWith("data:") || !url.includes(";base64,")) throw new TypeError("invalid image output. Pass a base64 data URI instead");
      const comma = url.indexOf(",");
      const mimeType = url.slice(5, comma).split(";")[0];
      output.push({ type: "image", data: url.slice(comma + 1).replace(/\s+/g, ""), mimeType });
    },
    exit: () => { throw EXIT; },
    store: (key, value) => {
      if (typeof key !== "string") throw new TypeError("store() key must be a string");
      if (value === undefined) { stored.delete(key); writes.set(key, undefined); return; }
      const json = JSON.stringify(value);
      if (json === undefined) throw new TypeError("store(" + JSON.stringify(key) + ") value is not JSON-serializable");
      if (json.length > 262144) throw new RangeError("store(" + JSON.stringify(key) + ") value has " + json.length + " characters of JSON, more than the limit of 262144.");
      stored.set(key, JSON.parse(json));
      writes.set(key, json);
    },
    load: (key) => {
      if (typeof key !== "string") throw new TypeError("load() key must be a string");
      const value = stored.get(key);
      if (value === undefined) return undefined;
      return JSON.parse(JSON.stringify(value));
    },
    api: (...args) => apiImpl(cfg.tools ?? [], args),
    searchTools: async (query, opts = {}) => {
      const limit = opts && opts.limit ? opts.limit : 8;
      const want = String(query ?? "").toLowerCase();
      return (cfg.tools ?? []).filter(t => (t.description ?? "").toLowerCase().includes(want) || t.name.toLowerCase().includes(want)).slice(0, limit).map(t => ({ name: t.name, description: t.description ?? "" }));
    },
    describeTool: async (name) => {
      const t = (cfg.tools ?? []).find(t => t.name === name);
      return t ? (t.description ?? "") : undefined;
    },
    describeNamespace: async () => undefined,
  });
  ctx.globalThis = ctx;
  let ok = true;
  let value;
  let error;
  try {
    const source = `(async () => {\n${cfg.code}\n})()`;
    const script = new vm.Script(source, { filename: "codemode-script.js" });
    value = await script.runInContext(ctx);
  } catch (e) {
    if (e === EXIT) { ok = true; }
    else { ok = false; error = formatError(e); }
  }
  const writeEntries = [];
  for (const [key, json] of writes) writeEntries.push(json === undefined ? [key] : [key, json]);
  const valueForHost = value === undefined ? null : valueText(value);
  send({ type: "done", ok, error, output, writes: writeEntries, valueText: value === undefined ? null : valueForHost });
}

function apiImpl(tools, args) {
  const flat = args.flat();
  const name = flat[0];
  if (typeof name === "string") {
    const t = tools.find(t => t.name === name || t.jsName === name);
    if (t) return `declare const tools: { ${t.jsName}(args: unknown): Promise<unknown>; };\n\n${t.description ?? ""}`;
  }
  return "No matching API.";
}

process.stdin.on("end", () => process.exit(0));
""";
}
