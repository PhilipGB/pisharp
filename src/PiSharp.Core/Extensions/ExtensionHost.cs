using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using PiSharp.Core.Json;
using PiSharp.Core.Paths;

namespace PiSharp.Core.Extensions;

public sealed class ExtensionErrorInfo
{
    public required string ExtensionPath { get; init; }
    public required string Event { get; init; }
    public required string Error { get; init; }
    public string? Stack { get; init; }
}

public sealed class ExtensionLoadError
{
    public required string Path { get; init; }
    public required string Error { get; init; }
}

public sealed class ExtensionHostClient : IAsyncDisposable
{
    private readonly Process _process;
    private readonly StreamWriter _stdin;
    private readonly StreamReader _stdout;
    private readonly StreamReader _stderr;
    private readonly object _writeLock = new();
    private readonly ConcurrentDictionary<string, TaskCompletionSource<JsonNode?>> _pending = new();
    private readonly TaskCompletionSource _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _exited = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly StringBuilder _stderrBuffer = new();
    private readonly BlockingCollection<Action> _pumpQueue = new(new ConcurrentQueue<Action>());
    private readonly PumpContext _pumpContext;
    private long _nextRequestId;
    private int _disposed;

    public Func<string, JsonNode?, Task<JsonNode?>>? RequestHandler { get; set; }
    public EventHandlerFunc? OnExtensionError { get; set; }
    public delegate void EventHandlerFunc(ExtensionErrorInfo error);
    public string StderrText { get { lock (_stderrBuffer) return _stderrBuffer.ToString(); } }

    private sealed class PumpContext : SynchronizationContext
    {
        private readonly BlockingCollection<Action> _queue;
        public PumpContext(BlockingCollection<Action> queue) { _queue = queue; }
        public override void Post(SendOrPostCallback d, object? state)
        {
            if (_queue.IsAddingCompleted) return;
            try { _queue.Add(() => d(state)); } catch (InvalidOperationException) { }
        }
        public override void Send(SendOrPostCallback d, object? state) => d(state);
        public override SynchronizationContext CreateCopy() => this;
    }

    private ExtensionHostClient(Process process)
    {
        _process = process;
        _stdin = new StreamWriter(process.StandardInput.BaseStream, new UTF8Encoding(false), 4096, leaveOpen: true) { AutoFlush = true };
        _stdout = process.StandardOutput;
        _stderr = process.StandardError;
        _pumpContext = new PumpContext(_pumpQueue);
        var pump = new Thread(PumpLoop) { IsBackground = true, Name = "PiSharp extension host pump" };
        pump.Start();
    }

    private void PumpLoop()
    {
        SynchronizationContext.SetSynchronizationContext(_pumpContext);
        try
        {
            foreach (var work in _pumpQueue.GetConsumingEnumerable())
            {
                SynchronizationContext.SetSynchronizationContext(_pumpContext);
                try { work(); }
                catch { }
            }
        }
        catch { }
    }

    private void EnqueuePump(Action action)
    {
        if (_pumpQueue.IsAddingCompleted) return;
        try { _pumpQueue.Add(action); } catch (InvalidOperationException) { }
    }

    public static string ResolveHostScript()
    {
        var env = Environment.GetEnvironmentVariable("PI_EXTENSION_HOST");
        if (!string.IsNullOrEmpty(env) && File.Exists(env)) return PiPaths.ResolvePath(env);
        var baseDir = AppContext.BaseDirectory;
        var bundled = Path.Combine(baseDir, "extension-host", "host.mjs");
        if (File.Exists(bundled)) return bundled;
        var dir = new DirectoryInfo(baseDir);
        while (dir is not null)
        {
            var candidate = Path.Combine(dir.FullName, "src", "PiSharp.ExtensionHost", "host.mjs");
            if (File.Exists(candidate)) return candidate;
            dir = dir.Parent;
        }
        var cwdCandidate = Path.Combine(Directory.GetCurrentDirectory(), "src", "PiSharp.ExtensionHost", "host.mjs");
        if (File.Exists(cwdCandidate)) return cwdCandidate;
        throw new FileNotFoundException("Extension host script host.mjs not found");
    }

    public static async Task<ExtensionHostClient> StartAsync(string cwd, CancellationToken ct = default)
    {
        var hostScript = ResolveHostScript();
        var node = Environment.GetEnvironmentVariable("PI_NODE_EXECUTABLE");
        if (string.IsNullOrEmpty(node)) node = "node";
        var psi = new ProcessStartInfo
        {
            FileName = node,
            WorkingDirectory = cwd,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            StandardOutputEncoding = new UTF8Encoding(false),
            StandardErrorEncoding = new UTF8Encoding(false),
        };
        psi.ArgumentList.Add(hostScript);
        psi.Environment["NODE_NO_WARNINGS"] = "1";
        psi.Environment["PI_EXTENSION_HOST"] = hostScript;
        Process process;
        try
        {
            process = Process.Start(psi) ?? throw new InvalidOperationException("failed to start extension host");
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException($"Failed to start extension host: {ex.Message}", ex);
        }
        var client = new ExtensionHostClient(process);
        client.StartLoops();
        using var readyCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        readyCts.CancelAfter(TimeSpan.FromSeconds(15));
        try
        {
            await client._ready.Task.WaitAsync(readyCts.Token).ConfigureAwait(false);
        }
        catch
        {
            var stderr = client.StderrText;
            await client.DisposeAsync().ConfigureAwait(false);
            throw new InvalidOperationException($"Extension host did not become ready{(stderr.Length > 0 ? ": " + stderr.Trim() : "")}");
        }
        return client;
    }

    private void StartLoops()
    {
        _ = Task.Run(async () =>
        {
            try
            {
                while (true)
                {
                        var line = await _stdout.ReadLineAsync().ConfigureAwait(false);
                    if (line is null) break;
                    if (string.IsNullOrWhiteSpace(line)) continue;
                    HandleLine(line);
                }
            }
            catch { }
            finally
            {
                FailAllPending("Extension host exited");
                _exited.TrySetResult();
            }
        });
        _ = Task.Run(async () =>
        {
            try
            {
                while (true)
                {
                    var line = await _stderr.ReadLineAsync().ConfigureAwait(false);
                    if (line is null) break;
                    lock (_stderrBuffer)
                    {
                        if (_stderrBuffer.Length < 65536) _stderrBuffer.AppendLine(line);
                    }
                }
            }
            catch { }
        });
    }

    private void HandleLine(string line)
    {
        JsonObject? msg;
        try { msg = PiJson.Parse(line) as JsonObject; }
        catch { return; }
        if (msg is null) return;
        var idNode = msg.TryGetPropertyValue("id", out var idValue) ? idValue : null;
        var method = PiJson.Str(msg, "method");
        if (method is not null && idNode is not null)
        {
            var idClone = idNode.DeepClone();
            var parameters = msg.TryGetPropertyValue("params", out var p) ? p?.DeepClone() : null;
            EnqueuePump(() =>
            {
                var handler = RequestHandler;
                Task<JsonNode?> task;
                try
                {
                    task = handler is null ? Task.FromResult<JsonNode?>(null) : handler(method, parameters);
                }
                catch (Exception ex)
                {
                    WriteMessage(new JsonObject
                    {
                        ["jsonrpc"] = "2.0",
                        ["id"] = idClone,
                        ["error"] = new JsonObject { ["code"] = -32000, ["message"] = ex.Message },
                    });
                    return;
                }
                if (task.IsCompleted)
                {
                    CompleteHostResponse(task, idClone);
                }
                else
                {
                    task.ContinueWith(t => _pumpContext.Post(_ => CompleteHostResponse(t, idClone), null), TaskScheduler.Default);
                }
            });
            return;
        }
        if (idNode is not null && method is null)
        {
            var key = IdKey(idNode);
            if (!_pending.TryRemove(key, out var tcs)) return;
            if (msg.TryGetPropertyValue("error", out var errorNode) && errorNode is JsonObject error)
            {
                var ex = new InvalidOperationException(PiJson.Str(error, "message") ?? "Extension host request failed");
                tcs.TrySetException(ex);
            }
            else
            {
                tcs.TrySetResult(msg.TryGetPropertyValue("result", out var result) ? result?.DeepClone() : null);
            }
            return;
        }
        if (method is null) return;
        if (method == "ready")
        {
            _ready.TrySetResult();
        }
        else if (method == "extensionError")
        {
            var p = msg["params"] as JsonObject;
            if (p is not null)
            {
                OnExtensionError?.Invoke(new ExtensionErrorInfo
                {
                    ExtensionPath = PiJson.Str(p, "extensionPath") ?? "<unknown>",
                    Event = PiJson.Str(p, "event") ?? "<unknown>",
                    Error = PiJson.Str(p, "error") ?? "",
                    Stack = PiJson.Str(p, "stack"),
                });
            }
        }
    }

    private void CompleteHostResponse(Task<JsonNode?> task, JsonNode idClone)
    {
        if (task.IsFaulted)
        {
            var ex = task.Exception?.GetBaseException();
            WriteMessage(new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = idClone,
                ["error"] = new JsonObject { ["code"] = -32000, ["message"] = ex?.Message ?? "Extension host request failed" },
            });
        }
        else if (task.IsCanceled)
        {
            WriteMessage(new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = idClone,
                ["error"] = new JsonObject { ["code"] = -32000, ["message"] = "Extension host request cancelled" },
            });
        }
        else
        {
            WriteMessage(new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = idClone,
                ["result"] = task.Result?.DeepClone(),
            });
        }
    }

    private static string IdKey(JsonNode? id)
    {
        if (id is JsonValue v && v.TryGetValue<string>(out var s)) return s;
        return id?.ToJsonString(PiJson.CompactOptions) ?? "null";
    }

    private void FailAllPending(string message)
    {
        foreach (var (key, tcs) in _pending)
        {
            if (_pending.TryRemove(key, out var removed))
                removed.TrySetException(new InvalidOperationException(message));
        }
    }

    private void WriteMessage(JsonObject message)
    {
        var line = PiJson.Stringify(message);
        lock (_writeLock)
        {
            try
            {
                _stdin.WriteLine(line);
                _stdin.Flush();
            }
            catch { }
        }
    }

    public async Task<JsonNode?> SendRequestAsync(string method, JsonNode? parameters, CancellationToken ct = default, TimeSpan? timeout = null)
    {
        if (Volatile.Read(ref _disposed) != 0 || _exited.Task.IsCompleted)
            throw new InvalidOperationException("Extension host is not running");
        var id = "c" + Interlocked.Increment(ref _nextRequestId);
        var tcs = new TaskCompletionSource<JsonNode?>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending[id] = tcs;
        try
        {
            WriteMessage(new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = id,
                ["method"] = method,
                ["params"] = parameters?.DeepClone(),
            });
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct);
            if (timeout is not null) linked.CancelAfter(timeout.Value);
            using var reg = linked.Token.Register(() =>
            {
                if (_pending.TryRemove(id, out var removed))
                    removed.TrySetException(new OperationCanceledException("Extension host request timed out or was cancelled"));
            });
            return await tcs.Task.ConfigureAwait(false);
        }
        catch
        {
            _pending.TryRemove(id, out _);
            throw;
        }
    }

    public async Task SendNotificationAsync(string method, JsonNode? parameters)
    {
        if (Volatile.Read(ref _disposed) != 0 || _exited.Task.IsCompleted) return;
        try
        {
            WriteMessage(new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["method"] = method,
                ["params"] = parameters?.DeepClone(),
            });
        }
        catch { }
        await Task.CompletedTask.ConfigureAwait(false);
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        try
        {
            if (!_exited.Task.IsCompleted)
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                try { await SendRequestAsync("shutdown", new JsonObject(), cts.Token).ConfigureAwait(false); } catch { }
                try { _stdin.Close(); } catch { }
                try { if (!_process.WaitForExit(2000)) _process.Kill(entireProcessTree: true); } catch { }
            }
        }
        finally
        {
            try { _pumpQueue.CompleteAdding(); } catch { }
            FailAllPending("Extension host disposed");
            try { _process.Dispose(); } catch { }
        }
    }
}

public sealed class DiscoveredExtension
{
    public required string Path { get; init; }
    public required JsonObject SourceInfo { get; init; }
}

public static class ExtensionDiscovery
{
    private static bool IsExtensionFile(string name) =>
        name.EndsWith(".ts", StringComparison.Ordinal) || name.EndsWith(".js", StringComparison.Ordinal);

    private static List<string> ResolveExtensionEntries(string dir)
    {
        var packageJson = Path.Combine(dir, "package.json");
        if (File.Exists(packageJson))
        {
            try
            {
                if (JsonNode.Parse(File.ReadAllText(packageJson)) is JsonObject manifest &&
                    manifest["pi"] is JsonObject pi && PiJson.Arr(pi, "extensions") is { } entries)
                {
                    var resolved = new List<string>();
                    foreach (var entry in entries)
                    {
                        if (entry is JsonValue v && v.TryGetValue<string>(out var rel))
                        {
                            var path = Path.GetFullPath(Path.Combine(dir, rel));
                            if (File.Exists(path) || Directory.Exists(path)) resolved.Add(path);
                        }
                    }
                    if (resolved.Count > 0) return resolved;
                }
            }
            catch { }
        }
        var indexTs = Path.Combine(dir, "index.ts");
        if (File.Exists(indexTs)) return [indexTs];
        var indexJs = Path.Combine(dir, "index.js");
        if (File.Exists(indexJs)) return [indexJs];
        return [];
    }

    private static List<string> DiscoverInDir(string dir)
    {
        var discovered = new List<string>();
        if (!Directory.Exists(dir)) return discovered;
        List<FileSystemInfo> entries;
        try
        {
            entries = new DirectoryInfo(dir).EnumerateFileSystemInfos()
                .OrderBy(e => e.Name, StringComparer.Ordinal).ToList();
        }
        catch { return discovered; }
        foreach (var entry in entries)
        {
            var entryPath = entry.FullName;
            if ((entry is FileInfo || entry.LinkTarget is not null) && IsExtensionFile(entry.Name))
            {
                discovered.Add(entryPath);
                continue;
            }
            if (entry is DirectoryInfo || entry.LinkTarget is not null)
                discovered.AddRange(ResolveExtensionEntries(entryPath));
        }
        return discovered;
    }

    private static void AddPath(List<string> all, HashSet<string> seen, string path)
    {
        var key = PiPaths.ComparisonKey(path);
        if (seen.Add(key)) all.Add(path);
    }

    public static List<DiscoveredExtension> DiscoverEntries(string cwd, string agentDir, bool projectTrusted, IReadOnlyList<string>? explicitPaths, bool noExtensions)
    {
        var resolvedCwd = PiPaths.ResolvePath(cwd);
        var resolvedAgentDir = PiPaths.ResolvePath(agentDir);
        var all = new List<DiscoveredExtension>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        void AddPath(string path, string source, string scope, string? baseDir)
        {
            var full = Path.GetFullPath(path);
            var key = PiPaths.ComparisonKey(full);
            if (!seen.Add(key)) return;
            var info = new JsonObject
            {
                ["path"] = full,
                ["source"] = source,
                ["scope"] = scope,
                ["origin"] = "top-level",
            };
            if (baseDir is not null) info["baseDir"] = baseDir;
            all.Add(new DiscoveredExtension { Path = full, SourceInfo = info });
        }
        foreach (var raw in explicitPaths ?? [])
        {
            if (raw.StartsWith("builtin:", StringComparison.Ordinal)) continue;
            var resolved = PiPaths.IsLocalPath(raw) ? Path.GetFullPath(PiPaths.ResolvePath(raw, resolvedCwd)) : raw;
            if (Directory.Exists(resolved))
            {
                var entries = ResolveExtensionEntries(resolved);
                if (entries.Count > 0)
                {
                    foreach (var entry in entries) AddPath(entry, "cli", "temporary", null);
                }
                else
                {
                    foreach (var entry in DiscoverInDir(resolved)) AddPath(entry, "cli", "temporary", null);
                }
                continue;
            }
            AddPath(resolved, "cli", "temporary", null);
        }
        if (!noExtensions)
        {
            var projectBase = Path.Combine(resolvedCwd, ".pi");
            var projectDir = Path.Combine(projectBase, "extensions");
            if (projectTrusted)
                foreach (var path in DiscoverInDir(projectDir))
                    AddPath(path, "auto", "project", projectBase);
            var globalBase = resolvedAgentDir;
            foreach (var path in DiscoverInDir(Path.Combine(resolvedAgentDir, "extensions")))
                AddPath(path, "auto", "user", globalBase);
        }
        return all;
    }

    public static List<string> Discover(string cwd, string agentDir, bool projectTrusted, IReadOnlyList<string>? explicitPaths, bool noExtensions) =>
        DiscoverEntries(cwd, agentDir, projectTrusted, explicitPaths, noExtensions).Select(e => e.Path).ToList();
}
