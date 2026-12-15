using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using System.Text.Json.Nodes;
using PiSharp.Core.Config;
using PiSharp.Core.Json;
using PiSharp.Core.Models;
using PiSharp.Core.Paths;
using PiSharp.Core.Session;
using PiSharp.Core.Tools;

namespace PiSharp.Core.Extensions;

public sealed class ExtensionToolMetadata
{
    public required string ExtensionPath { get; init; }
    public required string Name { get; init; }
    public required string Label { get; init; }
    public required string Description { get; init; }
    public string? PromptSnippet { get; init; }
    public IReadOnlyList<string> PromptGuidelines { get; init; } = [];
    public required JsonObject Parameters { get; init; }
    public JsonNode? OutputSchema { get; init; }
    public string Exposure { get; init; } = "direct";
    public bool? DefaultActive { get; init; }
    public JsonNode? ConstrainedSampling { get; init; }
    public JsonNode? Namespace { get; init; }
    public JsonNode? Annotations { get; init; }
    public string? ExecutionMode { get; init; }
    public string? RenderShell { get; init; }
    public bool HasPrepareArguments { get; init; }
}

public sealed class ExtensionCommandMetadata
{
    public required string Name { get; init; }
    public string? Description { get; init; }
    public string? ArgumentHint { get; init; }
    public required string ExtensionPath { get; init; }
}

public sealed class ExtensionShortcutMetadata
{
    public required string Shortcut { get; init; }
    public string? Description { get; init; }
    public required string ExtensionPath { get; init; }
}

public sealed class ExtensionFlagMetadata
{
    public required string Name { get; init; }
    public string? Description { get; init; }
    public required string Type { get; init; }
    public JsonNode? Default { get; init; }
    public required string ExtensionPath { get; init; }
}

public sealed class ExtensionProviderMetadata
{
    public required string Name { get; init; }
    public required JsonObject Config { get; init; }
    public required string ExtensionPath { get; init; }
}

public sealed class ExtensionLoadOptions
{
    public required string Cwd { get; init; }
    public required string AgentDir { get; init; }
    public required bool ProjectTrusted { get; init; }
    public required string Mode { get; init; }
    public bool NoExtensions { get; init; }
    public IReadOnlyList<string>? ExplicitExtensions { get; init; }
    public Dictionary<string, object>? FlagValues { get; init; }
    public CancellationToken CancellationToken { get; init; }
}

public sealed class ExtensionRunner : IAsyncDisposable
{
    public ExtensionHostClient? Host { get; private set; }
    public List<ExtensionLoadError> Errors { get; } = new();
    public List<JsonObject> Warnings { get; } = new();
    public List<ExtensionToolMetadata> Tools { get; } = new();
    public List<ExtensionCommandMetadata> Commands { get; } = new();
    public List<ExtensionShortcutMetadata> Shortcuts { get; } = new();
    public List<ExtensionFlagMetadata> Flags { get; } = new();
    public List<ExtensionProviderMetadata> Providers { get; } = new();
    public List<JsonObject> McpServers { get; } = new();
    public Action<List<JsonObject>>? McpServersChangedHandler { get; set; }
    private readonly Dictionary<string, JsonObject> _sourceInfoByPath = new(StringComparer.Ordinal);
    public JsonObject SourceInfoFor(string extensionPath)
    {
        if (_sourceInfoByPath.TryGetValue(extensionPath, out var info)) return (JsonObject)info.DeepClone();
        return new JsonObject
        {
            ["path"] = extensionPath,
            ["source"] = "local",
            ["scope"] = "temporary",
            ["origin"] = "top-level",
        };
    }
    public List<string> LoadedExtensionPaths { get; } = new();
    public List<(string Type, string Message)> FlagDiagnostics { get; } = new();
    public string Cwd { get; private set; } = "";
    public string AgentDir { get; private set; } = "";
    public string Mode { get; private set; } = "print";
    public bool HasUI { get; private set; }
    public bool ProjectTrusted { get; private set; }
    public IExtensionUiContext? Ui { get; private set; }
    public AgentSession? Session { get; private set; }
    public Action<ExtensionErrorInfo>? ErrorHandler { get; set; }
    public Action? ShutdownRequested { get; set; }
    public Func<JsonObject, Task<JsonNode?>>? ReloadHandler { get; set; }
    public Func<JsonObject, Task<JsonNode?>>? NewSessionHandler { get; set; }
    public Func<JsonObject, Task<JsonNode?>>? ForkHandler { get; set; }
    public Func<JsonObject, Task<JsonNode?>>? NavigateTreeHandler { get; set; }
    public Func<JsonObject, Task<JsonNode?>>? SwitchSessionHandler { get; set; }
    public Func<string, string, string?, JsonObject, Task<JsonNode?>>? ExecuteNestedToolHandler { get; set; }
    private readonly ConcurrentDictionary<string, Func<JsonNode, Task>> _toolUpdates = new();
    private int _executionCounter;
    private JsonObject _lastContextSnapshot = new();

    public bool IsLoaded => Host is not null;

    public async Task<bool> LoadAsync(ExtensionLoadOptions options)
    {
        Cwd = PiPaths.ResolvePath(options.Cwd);
        AgentDir = PiPaths.ResolvePath(options.AgentDir);
        ProjectTrusted = options.ProjectTrusted;
        Mode = options.Mode;
        FlagDiagnostics.Clear();
        Errors.Clear();
        Warnings.Clear();
        _sourceInfoByPath.Clear();
        var discovered = ExtensionDiscovery.DiscoverEntries(Cwd, AgentDir, ProjectTrusted, options.ExplicitExtensions, options.NoExtensions);
        var paths = discovered.Select(d => d.Path).ToList();
        foreach (var entry in discovered)
            _sourceInfoByPath[entry.Path] = (JsonObject)entry.SourceInfo.DeepClone();
        if (paths.Count > 0)
        {
            Host = await ExtensionHostClient.StartAsync(Cwd, options.CancellationToken).ConfigureAwait(false);
            Host.RequestHandler = HandleHostRequestAsync;
            Host.OnExtensionError = info =>
            {
                if (ErrorHandler is not null) ErrorHandler(info);
                else Console.Error.WriteLine($"Extension error ({info.ExtensionPath}): {info.Error}");
            };
            var exts = new JsonArray();
            foreach (var entry in discovered)
                exts.Add(new JsonObject
                {
                    ["path"] = entry.Path,
                    ["resolvedPath"] = entry.Path,
                    ["sourceInfo"] = entry.SourceInfo.DeepClone(),
                });
            var result = await Host.SendRequestAsync("load", new JsonObject
            {
                ["extensions"] = exts,
                ["cwd"] = Cwd,
                ["agentDir"] = AgentDir,
                ["mode"] = Mode,
                ["flagValues"] = new JsonObject(),
            }, options.CancellationToken, TimeSpan.FromSeconds(60)).ConfigureAwait(false) as JsonObject
                ?? throw new InvalidOperationException("Extension host returned an invalid load result");
            ApplyMetadata(result);
            foreach (var error in PiJson.Arr(result, "errors")?.OfType<JsonObject>() ?? [])
            {
                Errors.Add(new ExtensionLoadError
                {
                    Path = PiJson.Str(error, "path") ?? "",
                    Error = PiJson.Str(error, "error") ?? "",
                });
            }
        }
        var unknownFlags = new List<string>();
        var effectiveFlags = new JsonObject();
        foreach (var (key, value) in options.FlagValues ?? new Dictionary<string, object>())
        {
            var flag = Flags.FirstOrDefault(f => f.Name == key);
            if (flag is null)
            {
                unknownFlags.Add(key);
                continue;
            }
            if (flag.Type == "boolean") effectiveFlags[key] = true;
            else if (value is string text) effectiveFlags[key] = text;
            else FlagDiagnostics.Add(("error", $"Extension flag \"--{key}\" requires a value"));
        }
        if (unknownFlags.Count > 0)
            FlagDiagnostics.Add(("error", $"Unknown option{(unknownFlags.Count == 1 ? "" : "s")}: {string.Join(", ", unknownFlags.Select(n => "--" + n))}"));
        if (Host is not null && effectiveFlags.Count > 0)
            await Host.SendRequestAsync("setFlagValues", new JsonObject { ["flagValues"] = effectiveFlags }, options.CancellationToken).ConfigureAwait(false);
        return paths.Count > 0;
    }

    public void AttachSession(AgentSession session, IExtensionUiContext? ui, string mode, bool hasUI)
    {
        Session = session;
        Ui = ui;
        Mode = mode;
        HasUI = hasUI;
        Cwd = session.Cwd;
        AgentDir = session.AgentDir;
    }

    public void SetErrorHandler(Action<ExtensionErrorInfo>? handler) => ErrorHandler = handler;

    private void ApplyMetadata(JsonObject result)
    {
        LoadedExtensionPaths.Clear();
        Tools.Clear();
        Commands.Clear();
        Shortcuts.Clear();
        Flags.Clear();
        Providers.Clear();
        McpServers.Clear();
        foreach (var srv in PiJson.Arr(result, "mcpServers")?.OfType<JsonObject>() ?? [])
            McpServers.Add((JsonObject)srv.DeepClone());
        foreach (var ext in PiJson.Arr(result, "extensions")?.OfType<JsonObject>() ?? [])
        {
            if (PiJson.Str(ext, "path") is { } path) LoadedExtensionPaths.Add(path);
        }
        foreach (var tool in PiJson.Arr(result, "tools")?.OfType<JsonObject>() ?? [])
        {
            Tools.Add(new ExtensionToolMetadata
            {
                ExtensionPath = PiJson.Str(tool, "extensionPath") ?? "",
                Name = PiJson.Str(tool, "name") ?? "",
                Label = PiJson.Str(tool, "label") ?? PiJson.Str(tool, "name") ?? "",
                Description = PiJson.Str(tool, "description") ?? "",
                PromptSnippet = PiJson.Str(tool, "promptSnippet"),
                PromptGuidelines = PiJson.Arr(tool, "promptGuidelines")?.OfType<JsonValue>().Select(v => v.TryGetValue<string>(out var s) ? s : null).Where(s => s is not null).Cast<string>().ToList() ?? [],
                Parameters = PiJson.Obj(tool, "parameters") is { } p ? (JsonObject)p.DeepClone() : new JsonObject { ["type"] = "object", ["properties"] = new JsonObject() },
                OutputSchema = tool["outputSchema"]?.DeepClone(),
                Exposure = PiJson.Str(tool, "exposure") ?? "direct",
                DefaultActive = PiJson.Bool(tool, "defaultActive"),
                ConstrainedSampling = tool["constrainedSampling"]?.DeepClone(),
                Namespace = tool["namespace"]?.DeepClone(),
                Annotations = tool["annotations"]?.DeepClone(),
                ExecutionMode = PiJson.Str(tool, "executionMode"),
                RenderShell = PiJson.Str(tool, "renderShell"),
                HasPrepareArguments = PiJson.Bool(tool, "hasPrepareArguments") == true,
            });
        }
        foreach (var command in PiJson.Arr(result, "commands")?.OfType<JsonObject>() ?? [])
        {
            Commands.Add(new ExtensionCommandMetadata
            {
                Name = PiJson.Str(command, "name") ?? "",
                Description = PiJson.Str(command, "description"),
                ArgumentHint = PiJson.Str(command, "argumentHint"),
                ExtensionPath = PiJson.Str(command, "extensionPath") ?? "",
            });
        }
        foreach (var shortcut in PiJson.Arr(result, "shortcuts")?.OfType<JsonObject>() ?? [])
        {
            Shortcuts.Add(new ExtensionShortcutMetadata
            {
                Shortcut = PiJson.Str(shortcut, "shortcut") ?? "",
                Description = PiJson.Str(shortcut, "description"),
                ExtensionPath = PiJson.Str(shortcut, "extensionPath") ?? "",
            });
        }
        foreach (var flag in PiJson.Arr(result, "flags")?.OfType<JsonObject>() ?? [])
        {
            Flags.Add(new ExtensionFlagMetadata
            {
                Name = PiJson.Str(flag, "name") ?? "",
                Description = PiJson.Str(flag, "description"),
                Type = PiJson.Str(flag, "type") ?? "string",
                Default = flag["default"]?.DeepClone(),
                ExtensionPath = PiJson.Str(flag, "extensionPath") ?? "",
            });
        }
        foreach (var provider in PiJson.Arr(result, "providers")?.OfType<JsonObject>() ?? [])
        {
            if (PiJson.Str(provider, "name") is { } name && PiJson.Obj(provider, "config") is { } config)
            {
                Providers.Add(new ExtensionProviderMetadata
                {
                    Name = name,
                    Config = (JsonObject)config.DeepClone(),
                    ExtensionPath = PiJson.Str(provider, "extensionPath") ?? "",
                });
            }
        }
    }

    public async Task<JsonObject> RefreshMetadataAsync(CancellationToken ct = default)
    {
        if (Host is null) return new JsonObject();
        var result = await Host.SendRequestAsync("metadata", new JsonObject(), ct).ConfigureAwait(false) as JsonObject ?? new JsonObject();
        ApplyMetadata(result);
        return result;
    }

    private async Task ReloadHostCoreAsync(JsonObject? activeSeed, CancellationToken ct)
    {
        if (Host is null) return;
        var result = await Host.SendRequestAsync("reloadExtensions", new JsonObject(), ct, TimeSpan.FromSeconds(60)).ConfigureAwait(false) as JsonObject
            ?? throw new InvalidOperationException("Extension host returned an invalid reload result");
        ApplyMetadata(result);
        foreach (var error in PiJson.Arr(result, "errors")?.OfType<JsonObject>() ?? [])
        {
            Errors.Add(new ExtensionLoadError
            {
                Path = PiJson.Str(error, "path") ?? "",
                Error = PiJson.Str(error, "error") ?? "",
            });
        }
        if (Session is not null)
        {
            var active = activeSeed?["activeTools"] is JsonArray arr
                ? arr.OfType<JsonValue>().Select(v => v.TryGetValue<string>(out var s) ? s : null).Where(s => s is not null).Cast<string>().ToList()
                : Session.GetActiveToolNames().ToList();
            Session.Tools.RemoveAll(t => t is ExtensionTool);
            var newTools = CreateTools().ToList();
            Session.Tools.AddRange(newTools);
            foreach (var tool in newTools)
            {
                if (!active.Contains(tool.Name) && tool.Exposure is "direct" or "model-only" && tool.DefaultActive != false)
                    active.Add(tool.Name);
            }
            Session.SetActiveToolNames(active);
        }
    }

    public async Task<JsonObject> ReloadAsync(CancellationToken ct = default)
    {
        if (Host is null) return BuildContextSnapshot();
        if (Session is not null && Session.IsStreaming)
            throw new InvalidOperationException("Wait for the current response to finish before reloading.");
        if (Session is not null && Session.IsCompacting)
            throw new InvalidOperationException("Wait for compaction to finish before reloading.");
        if (Session is not null)
            await EmitEventAsync(new JsonObject { ["type"] = "session_shutdown", ["reason"] = "reload" }, ct: ct).ConfigureAwait(false);
        await ReloadHostCoreAsync(null, ct).ConfigureAwait(false);
        if (Session is not null)
        {
            AttachSession(Session, Ui, Mode, HasUI);
            await EmitSessionStartAsync("reload", null, ct).ConfigureAwait(false);
        }
        return BuildContextSnapshot();
    }

    public async Task<JsonObject> RebindSessionAsync(AgentSession newSession, string reason, string? previousSessionFile, string? targetSessionFile, Action subscribeNewSession, CancellationToken ct = default)
    {
        if (Host is null) return BuildContextSnapshot();
        if (Session is not null)
        {
            var shutdown = new JsonObject { ["type"] = "session_shutdown", ["reason"] = reason };
            if (targetSessionFile is not null) shutdown["targetSessionFile"] = targetSessionFile;
            await EmitEventAsync(shutdown, ct: ct).ConfigureAwait(false);
        }
        var savedActive = Session?.GetActiveToolNames() is { } names
            ? new JsonObject { ["activeTools"] = new JsonArray(names.Select(n => (JsonNode?)JsonValue.Create(n)).ToArray()) }
            : null;
        Session = newSession;
        Ui ??= null;
        newSession.Extensions = this;
        subscribeNewSession();
        AttachSession(newSession, Ui, Mode, HasUI);
        await ReloadHostCoreAsync(savedActive, ct).ConfigureAwait(false);
        AttachSession(newSession, Ui, Mode, HasUI);
        WireSessionHooks();
        await EmitSessionStartAsync(reason, previousSessionFile, ct).ConfigureAwait(false);
        return BuildContextSnapshot();
    }

    public IEnumerable<ITool> CreateTools()
    {
        foreach (var tool in Tools)
            yield return new ExtensionTool(this, tool);
    }

    public ExtensionToolMetadata? FindTool(string name) => Tools.FirstOrDefault(t => t.Name == name);

    public async Task<JsonNode?> EmitEventAsync(JsonObject ev, JsonObject? contextOverride = null, CancellationToken ct = default)
    {
        if (Host is null) return null;
        var context = contextOverride ?? BuildContextSnapshot();
        _lastContextSnapshot = context;
        return await Host.SendRequestAsync("emitEvent", new JsonObject
        {
            ["event"] = ev.DeepClone(),
            ["context"] = context,
        }, ct).ConfigureAwait(false);
    }

    public JsonObject BuildContextSnapshot(string? callerToolCallId = null)
    {
        var snapshot = new JsonObject
        {
            ["mode"] = Mode,
            ["hasUI"] = HasUI,
            ["cwd"] = Session?.Cwd ?? Cwd,
            ["isProjectTrusted"] = ProjectTrusted,
        };
        if (Session is null)
        {
            snapshot["activeTools"] = new JsonArray();
            snapshot["allTools"] = new JsonArray();
            snapshot["commands"] = new JsonArray();
            snapshot["settings"] = new JsonObject();
            snapshot["models"] = new JsonArray();
            snapshot["credentials"] = new JsonObject();
            return snapshot;
        }
        var session = Session;
        var manager = session.SessionManager;
        snapshot["sessionId"] = manager.SessionId;
        if (manager.SessionFile is not null) snapshot["sessionFile"] = manager.SessionFile;
        snapshot["sessionDir"] = manager.SessionDir;
        if (manager.GetSessionName() is { } name) snapshot["sessionName"] = name;
        snapshot["header"] = manager.Header.DeepClone();
        snapshot["entries"] = new JsonArray(manager.Entries.Select(e => (JsonNode?)e.DeepClone()).ToArray());
        snapshot["leafId"] = manager.LeafId;
        snapshot["tree"] = new JsonArray(manager.GetTree().Select(e => (JsonNode?)e.DeepClone()).ToArray());
        snapshot["messages"] = new JsonArray(session.Messages.Select(m => (JsonNode?)m.DeepClone()).ToArray());
        snapshot["sessionContext"] = new JsonObject
        {
            ["messages"] = new JsonArray(session.Messages.Select(m => (JsonNode?)m.DeepClone()).ToArray()),
            ["model"] = session.Model is null ? null : session.Model.Provider + "/" + session.Model.Id,
            ["thinkingLevel"] = session.ThinkingLevel,
        };
        snapshot["isIdle"] = !session.IsStreaming;
        snapshot["pendingMessageCount"] = session.PendingMessageCount;
        snapshot["thinkingLevel"] = session.ThinkingLevel;
        snapshot["systemPrompt"] = session.SystemPrompt;
        snapshot["settings"] = session.Settings.DeepClone();
        snapshot["activeTools"] = new JsonArray(session.GetActiveToolNames().Select(n => (JsonNode?)JsonValue.Create(n)).ToArray());
        snapshot["allTools"] = new JsonArray(session.Tools.Select(t => (JsonNode?)ToolInfoJson(t)).ToArray());
        snapshot["commands"] = new JsonArray(BuildCommandsJson().Select(c => (JsonNode?)c).ToArray());
        if (session.Model is not null) snapshot["model"] = session.Model.ToJson();
        var models = new JsonArray();
        foreach (var model in session.ModelRuntime.GetAvailable()) models.Add(model.ToJson());
        snapshot["models"] = models;
        var credentials = new JsonObject();
        foreach (var provider in session.ModelRuntime.GetAvailable().Select(m => m.Provider).Distinct())
        {
            var auth = session.ModelRuntime.GetAuthForProvider(provider);
            if (auth is not null)
                credentials[provider] = new JsonObject
                {
                    ["apiKey"] = auth.ApiKey,
                    ["oauth"] = auth.Type == "oauth",
                };
        }
        snapshot["credentials"] = credentials;
        if (session.GetContextUsage() is { } usage) snapshot["contextUsage"] = usage.DeepClone();
        snapshot["signalActive"] = session.IsStreaming;
        snapshot["signalAborted"] = false;
        if (callerToolCallId is not null)
        {
            snapshot["callerToolCallId"] = callerToolCallId;
            snapshot["tools"] = new JsonArray(session.Tools
                .Where(t => t.Exposure is "codemode" or "deferred" || (t.Exposure == "direct"))
                .Select(t => (JsonNode?)ToolInfoJson(t)).ToArray());
        }
        return snapshot;
    }

    private static JsonObject ToolInfoJson(ITool tool)
    {
        var declaration = tool.Declaration;
        var o = new JsonObject
        {
            ["name"] = tool.Name,
            ["label"] = tool.Label ?? tool.Name,
            ["description"] = PiJson.Str(declaration, "description") ?? "",
            ["parameters"] = PiJson.Obj(declaration, "parameters")?.DeepClone() ?? new JsonObject(),
            ["exposure"] = tool.Exposure,
        };
        if (tool.PromptSnippet is not null) o["promptSnippet"] = tool.PromptSnippet;
        if (tool.PromptGuidelines.Count > 0)
            o["promptGuidelines"] = new JsonArray(tool.PromptGuidelines.Select(g => (JsonNode?)JsonValue.Create(g)).ToArray());
        if (declaration["constrainedSampling"] is { } cs) o["constrainedSampling"] = cs.DeepClone();
        if (tool is ExtensionTool extInfoTool)
        {
            if (extInfoTool.Metadata.OutputSchema is { } os) o["outputSchema"] = os.DeepClone();
            o["sourceInfo"] = extInfoTool.Runner.SourceInfoFor(extInfoTool.Metadata.ExtensionPath);
        }
        return o;
    }

    private List<JsonObject> BuildCommandsJson()
    {
        var list = new List<JsonObject>();
        if (Session is null) return list;
        foreach (var command in Commands)
        {
            var o = new JsonObject
            {
                ["name"] = command.Name,
                ["source"] = "extension",
                ["sourceInfo"] = SourceInfoFor(command.ExtensionPath),
            };
            if (command.Description is not null) o["description"] = command.Description;
            list.Add(o);
        }
        foreach (var template in Session.ResourceLoader.PromptTemplates)
        {
            list.Add(new JsonObject
            {
                ["name"] = template.Name,
                ["description"] = template.Description,
                ["source"] = "prompt",
                ["sourceInfo"] = template.SourceInfo?.DeepClone() ?? new JsonObject
                {
                    ["path"] = template.FilePath,
                    ["source"] = "local",
                    ["scope"] = PiPaths.IsPathWithin(PiPaths.ResolvePath(AgentDir), template.FilePath) ? "user" : "project",
                    ["origin"] = "top-level",
                },
            });
        }
        foreach (var skill in Session.ResourceLoader.Skills)
        {
            list.Add(new JsonObject
            {
                ["name"] = $"skill:{skill.Name}",
                ["description"] = skill.Description,
                ["source"] = "skill",
                ["sourceInfo"] = skill.SourceInfo?.DeepClone() ?? new JsonObject
                {
                    ["path"] = skill.FilePath,
                    ["source"] = "local",
                    ["scope"] = PiPaths.IsPathWithin(PiPaths.ResolvePath(AgentDir), skill.FilePath) ? "user" : "project",
                    ["origin"] = "top-level",
                },
            });
        }
        return list;
    }

    public async Task<JsonObject> PrepareToolArgumentsAsync(string toolName, JsonObject args, CancellationToken ct = default)
    {
        if (Host is null) return args;
        var result = await Host.SendRequestAsync("prepareToolArguments", new JsonObject
        {
            ["toolName"] = toolName,
            ["args"] = args.DeepClone(),
        }, ct).ConfigureAwait(false);
        return result as JsonObject ?? args;
    }

    public async Task<JsonNode?> RunCommandAsync(string name, string args, CancellationToken ct = default)
    {
        if (Host is null) return null;
        return await Host.SendRequestAsync("runCommand", new JsonObject
        {
            ["name"] = name,
            ["args"] = args,
            ["context"] = BuildContextSnapshot(),
        }, ct).ConfigureAwait(false);
    }

    public async Task<JsonNode?> RunShortcutAsync(string shortcut, CancellationToken ct = default)
    {
        if (Host is null) return null;
        return await Host.SendRequestAsync("runShortcut", new JsonObject
        {
            ["shortcut"] = shortcut,
            ["context"] = BuildContextSnapshot(),
        }, ct).ConfigureAwait(false);
    }

    public async Task EmitSessionStartAsync(string reason, string? previousSessionFile = null, CancellationToken ct = default)
    {
        if (Host is null) return;
        var ev = new JsonObject { ["type"] = "session_start", ["reason"] = reason };
        if (previousSessionFile is not null) ev["previousSessionFile"] = previousSessionFile;
        await EmitEventAsync(ev, ct: ct).ConfigureAwait(false);
        var resources = await EmitEventAsync(new JsonObject
        {
            ["type"] = "resources_discover",
            ["cwd"] = Session?.Cwd ?? Cwd,
            ["reason"] = reason == "reload" ? "reload" : "startup",
        }, ct: ct).ConfigureAwait(false) as JsonObject;
        if (resources is not null && Session is not null)
        {
            string ExtensionSourceLabel(string extensionPath)
            {
                if (extensionPath.StartsWith('<') && extensionPath.EndsWith('>'))
                    return "extension:" + extensionPath.Trim('<', '>');
                return "extension:" + Path.GetFileNameWithoutExtension(extensionPath);
            }
            JsonObject ResourceSourceInfo(string extensionPath, string path)
            {
                var info = new JsonObject
                {
                    ["path"] = path,
                    ["source"] = ExtensionSourceLabel(extensionPath),
                    ["scope"] = "temporary",
                    ["origin"] = "top-level",
                };
                var baseDir = Path.GetDirectoryName(extensionPath);
                if (!string.IsNullOrEmpty(baseDir)) info["baseDir"] = baseDir;
                return info;
            }
            var skillPaths = PiJson.Arr(resources, "skillPaths")?.OfType<JsonObject>()
                .Select(p => (Path: PiJson.Str(p, "path"), ExtensionPath: PiJson.Str(p, "extensionPath") ?? ""))
                .Where(p => !string.IsNullOrEmpty(p.Path)).ToList() ?? [];
            var promptPaths = PiJson.Arr(resources, "promptPaths")?.OfType<JsonObject>()
                .Select(p => (Path: PiJson.Str(p, "path"), ExtensionPath: PiJson.Str(p, "extensionPath") ?? ""))
                .Where(p => !string.IsNullOrEmpty(p.Path)).ToList() ?? [];
            foreach (var entry in skillPaths)
            {
                var path = PiPaths.ResolvePath(entry.Path!, Cwd);
                var sourceInfo = ResourceSourceInfo(entry.ExtensionPath, path);
                var loaded = new List<SkillInfo>();
                if (File.Exists(path) && path.EndsWith(".md", StringComparison.Ordinal))
                {
                    var skill = ResourceLoader.LoadSkillFile(path, "extension", new List<string>());
                    if (skill is not null) loaded.Add(skill);
                }
                else if (Directory.Exists(path))
                {
                    loaded.AddRange(ResourceLoader.LoadSkillsFromDir(path, "extension"));
                }
                foreach (var skill in loaded)
                {
                    var skillInfo = (JsonObject)sourceInfo.DeepClone();
                    skillInfo["path"] = skill.FilePath;
                    AddSkillIfMissing(skill with { SourceInfo = skillInfo });
                }
            }
            void AddPromptFile(string path, JsonObject sourceInfo)
            {
                if (!path.EndsWith(".md", StringComparison.Ordinal)) return;
                var name = Path.GetFileNameWithoutExtension(path);
                if (Session.ResourceLoader.PromptTemplates.Any(t => t.Name == name)) return;
                try
                {
                    var raw = ModelConfig.StripBom(File.ReadAllText(path));
                    var (fm, body) = ResourceLoader.ParseFrontmatter(raw);
                    var desc = fm.TryGetValue("description", out var d) && d is string ds ? ds : "";
                    if (string.IsNullOrEmpty(desc))
                    {
                        var first = body.Split('\n').FirstOrDefault(l => !string.IsNullOrWhiteSpace(l))?.Trim() ?? "";
                        desc = first.Length > 60 ? first[..60] + "..." : first;
                    }
                    var hint = fm.TryGetValue("argument-hint", out var h) && h is string hs ? hs : null;
                    var promptInfo = (JsonObject)sourceInfo.DeepClone();
                    promptInfo["path"] = path;
                    Session.ResourceLoader.PromptTemplates.Add(new PromptTemplateInfo
                    {
                        Name = name,
                        Description = desc,
                        ArgumentHint = hint,
                        Content = body,
                        FilePath = path,
                        BaseDir = Path.GetDirectoryName(path) ?? "",
                        SourceInfo = promptInfo,
                    });
                }
                catch { }
            }
            foreach (var entry in promptPaths)
            {
                var path = PiPaths.ResolvePath(entry.Path!, Cwd);
                var sourceInfo = ResourceSourceInfo(entry.ExtensionPath, path);
                if (File.Exists(path)) AddPromptFile(path, sourceInfo);
                else if (Directory.Exists(path))
                {
                    foreach (var file in Directory.EnumerateFiles(path, "*.md").OrderBy(f => f, StringComparer.Ordinal))
                        AddPromptFile(file, sourceInfo);
                }
            }
        }
    }

    private void AddSkillIfMissing(SkillInfo skill)
    {
        if (Session is null) return;
        if (Session.ResourceLoader.Skills.Any(s => s.Name == skill.Name)) return;
        Session.ResourceLoader.Skills.Add(skill);
    }

    private async Task<JsonNode?> HandleHostRequestAsync(string method, JsonNode? parameters)
    {
        if (method == "toolUpdate")
        {
            var p = parameters as JsonObject;
            var id = PiJson.Str(p, "executionId") ?? "";
            if (_toolUpdates.TryGetValue(id, out var callback))
                await callback(p?["partial"]?.DeepClone() ?? new JsonObject()).ConfigureAwait(false);
            return null;
        }
        if (method == "action")
        {
            var p = parameters as JsonObject;
            var name = PiJson.Str(p, "name") ?? "";
            var args = PiJson.Obj(p, "args") ?? new JsonObject();
            return await HandleActionAsync(name, args, PiJson.Str(p, "extensionPath")).ConfigureAwait(false);
        }
        throw new InvalidOperationException($"Unknown extension host request: {method}");
    }

    private static string? Str(JsonObject o, string key) => PiJson.Str(o, key);

    private async Task<JsonNode?> HandleActionAsync(string name, JsonObject args, string? extensionPath)
    {
        switch (name)
        {
            case "ui.select":
            {
                var options = PiJson.Arr(args, "options")?.OfType<JsonValue>().Select(v => v.TryGetValue<string>(out var s) ? s : "").ToList() ?? [];
                var result = Ui is null ? null : await Ui.SelectAsync(Str(args, "title") ?? "", options, DialogOptions(args)).ConfigureAwait(false);
                return result is null ? null : JsonValue.Create(result);
            }
            case "ui.confirm":
            {
                var result = Ui is null ? false : await Ui.ConfirmAsync(Str(args, "title") ?? "", Str(args, "message") ?? "", DialogOptions(args)).ConfigureAwait(false);
                return JsonValue.Create(result);
            }
            case "ui.input":
            {
                var result = Ui is null ? null : await Ui.InputAsync(Str(args, "title") ?? "", Str(args, "placeholder"), DialogOptions(args)).ConfigureAwait(false);
                return result is null ? null : JsonValue.Create(result);
            }
            case "ui.editor":
            {
                var result = Ui is null ? null : await Ui.EditorAsync(Str(args, "title") ?? "", Str(args, "prefill")).ConfigureAwait(false);
                return result is null ? null : JsonValue.Create(result);
            }
            case "ui.custom":
                return null;
            case "ui.notify":
                Ui?.Notify(Str(args, "message") ?? "", Str(args, "type"));
                return null;
            case "ui.setStatus":
                Ui?.SetStatus(Str(args, "key") ?? "", Str(args, "text"));
                return null;
            case "ui.setWorkingMessage":
                Ui?.SetWorkingMessage(Str(args, "message"));
                return null;
            case "ui.setWorkingVisible":
                Ui?.SetWorkingVisible(PiJson.Bool(args, "visible") ?? false);
                return null;
            case "ui.setWorkingIndicator":
                Ui?.SetWorkingIndicator(args["options"]);
                return null;
            case "ui.setHiddenThinkingLabel":
                Ui?.SetHiddenThinkingLabel(Str(args, "label"));
                return null;
            case "ui.setWidget":
            {
                var key = Str(args, "key") ?? "";
                var contentNode = args["content"];
                object? content = null;
                if (contentNode is JsonValue v && v.TryGetValue<string>(out var text)) content = text;
                else if (contentNode is JsonArray arr) content = arr.Select(n => n is JsonValue jv && jv.TryGetValue<string>(out var s) ? s : PiJson.Stringify(n ?? null)).ToList();
                else if (contentNode is null) content = null;
                else content = PiJson.Stringify(contentNode);
                ExtensionWidgetOptions? wo = Str(args, "placement") is { } placement ? new ExtensionWidgetOptions { Placement = placement } : null;
                Ui?.SetWidget(key, content, wo);
                return null;
            }
            case "ui.setTitle":
                Ui?.SetTitle(Str(args, "title") ?? "");
                return null;
            case "ui.setFooter":
                Ui?.SetFooter(null);
                return null;
            case "ui.setHeader":
                Ui?.SetHeader(null);
                return null;
            case "ui.pasteToEditor":
                Ui?.PasteToEditor(Str(args, "text") ?? "");
                return null;
            case "ui.setEditorText":
                Ui?.SetEditorText(Str(args, "text") ?? "");
                return null;
            case "ui.setToolsExpanded":
                Ui?.SetToolsExpanded(PiJson.Bool(args, "expanded") ?? false);
                return null;
            case "ui.getEditorText":
                return JsonValue.Create(Ui?.GetEditorText() ?? "");
            case "appendEntry":
            {
                if (Session is null) return null;
                var customType = Str(args, "customType") ?? "";
                var data = args["data"]?.DeepClone();
                var id = Session.SessionManager.AppendCustomEntry(customType, data);
                var entry = Session.SessionManager.GetEntry(id);
                if (entry is not null) Session.EmitPublicEvent(new JsonObject { ["type"] = "entry_appended", ["entry"] = entry.DeepClone() });
                return new JsonObject { ["entry"] = entry?.DeepClone() };
            }
            case "appendUsage":
            {
                if (Session is null) return null;
                var record = PiJson.Obj(args, "record") ?? new JsonObject();
                var usage = PiJson.Obj(record, "usage") ?? new JsonObject();
                var entry = Session.SessionManager.AppendUsage(
                    Str(record, "kind") ?? "",
                    Str(record, "provider") ?? "",
                    Str(record, "model") ?? "",
                    usage,
                    Str(record, "note"));
                Session.EmitPublicEvent(new JsonObject { ["type"] = "entry_appended", ["entry"] = entry.DeepClone() });
                return new JsonObject { ["entry"] = entry.DeepClone() };
            }
            case "sendMessage":
            {
                if (Session is null) return null;
                var message = PiJson.Obj(args, "message") ?? new JsonObject();
                var options = PiJson.Obj(args, "options");
                if (PiJson.Bool(options, "triggerTurn") == true)
                {
                    _ = Task.Run(async () =>
                    {
                        try { await Session.SendCustomMessageAsync(message, options).ConfigureAwait(false); }
                        catch (Exception ex) { ReportHostError(new ExtensionErrorInfo { ExtensionPath = "<runtime>", Event = "send_message", Error = ex.Message }); }
                    });
                }
                else
                {
                    try { await Session.SendCustomMessageAsync(message, options).ConfigureAwait(false); }
                    catch (Exception ex) { ReportHostError(new ExtensionErrorInfo { ExtensionPath = "<runtime>", Event = "send_message", Error = ex.Message }); }
                }
                return null;
            }
            case "sendUserMessage":
            {
                if (Session is null) return null;
                var content = args["content"]?.DeepClone();
                var options = PiJson.Obj(args, "options");
                _ = Task.Run(async () =>
                {
                    try { await Session.SendUserMessageFromExtensionAsync(content, options).ConfigureAwait(false); }
                    catch (Exception ex) { ReportHostError(new ExtensionErrorInfo { ExtensionPath = "<runtime>", Event = "send_user_message", Error = ex.Message }); }
                });
                return null;
            }
            case "setSessionName":
            {
                if (Session is null) return null;
                Session.SetSessionName(Str(args, "name"), emitExtensionEvent: false);
                return null;
            }
            case "setLabel":
            {
                if (Session is null) return null;
                Session.SessionManager.AppendLabel(Str(args, "entryId") ?? "", Str(args, "label"));
                return null;
            }
            case "setActiveTools":
            {
                if (Session is null) return null;
                var names = PiJson.Arr(args, "toolNames")?.OfType<JsonValue>().Select(v => v.TryGetValue<string>(out var s) ? s : null).Where(s => s is not null).Cast<string>().ToList() ?? [];
                Session.SetActiveToolNames(names);
                return new JsonObject { ["activeTools"] = new JsonArray(Session.GetActiveToolNames().Select(n => (JsonNode?)JsonValue.Create(n)).ToArray()) };
            }
            case "setThinkingLevel":
            {
                if (Session is null) return null;
                var previous = Session.ThinkingLevel;
                Session.SetThinkingLevel(Str(args, "level") ?? "off");
                await EmitEventAsync(new JsonObject
                {
                    ["type"] = "thinking_level_select",
                    ["level"] = Session.ThinkingLevel,
                    ["previousLevel"] = previous,
                }).ConfigureAwait(false);
                return null;
            }
            case "setModel":
            {
                if (Session is null) return null;
                var modelArg = PiJson.Obj(args, "model");
                var provider = PiJson.Str(modelArg, "provider") ?? "";
                var id = PiJson.Str(modelArg, "id") ?? "";
                var model = Session.ModelRuntime.GetAvailable().FirstOrDefault(m => m.Provider == provider && m.Id == id);
                if (model is null || !Session.ModelRuntime.HasConfiguredAuth(model.Provider)) return JsonValue.Create(false);
                var previous = Session.Model;
                Session.SetModel(model);
                await EmitEventAsync(new JsonObject
                {
                    ["type"] = "model_select",
                    ["model"] = model.ToJson(),
                    ["previousModel"] = previous?.ToJson(),
                    ["source"] = "set",
                }).ConfigureAwait(false);
                return JsonValue.Create(true);
            }
            case "registerTool":
            {
                if (PiJson.Obj(args, "tool") is { } tool)
                {
                    var meta = MetadataFromToolJson(tool, extensionPath ?? "");
                    Tools.RemoveAll(t => t.Name == meta.Name);
                    Tools.Add(meta);
                    if (Session is not null)
                    {
                        var wasActive = Session.GetActiveToolNames().Contains(meta.Name);
                        Session.Tools.RemoveAll(t => t.Name == meta.Name);
                        Session.Tools.Add(new ExtensionTool(this, meta));
                        if (!wasActive && meta.Exposure is "direct" or "model-only" && meta.DefaultActive != false)
                        {
                            var next = Session.GetActiveToolNames().Append(meta.Name).ToList();
                            Session.SetActiveToolNames(next);
                        }
                    }
                }
                return null;
            }
            case "registerCommand":
            {
                var command = new ExtensionCommandMetadata
                {
                    Name = Str(args, "name") ?? "",
                    Description = Str(args, "description"),
                    ArgumentHint = Str(args, "argumentHint"),
                    ExtensionPath = extensionPath ?? "",
                };
                Commands.RemoveAll(c => c.Name == command.Name);
                Commands.Add(command);
                return null;
            }
            case "registerShortcut":
            {
                var shortcut = new ExtensionShortcutMetadata
                {
                    Shortcut = Str(args, "shortcut") ?? "",
                    Description = Str(args, "description"),
                    ExtensionPath = extensionPath ?? "",
                };
                Shortcuts.RemoveAll(s => s.Shortcut == shortcut.Shortcut);
                Shortcuts.Add(shortcut);
                return null;
            }
            case "registerFlag":
            {
                if (PiJson.Obj(args, "flag") is { } flag)
                {
                    var meta = new ExtensionFlagMetadata
                    {
                        Name = PiJson.Str(flag, "name") ?? "",
                        Description = PiJson.Str(flag, "description"),
                        Type = PiJson.Str(flag, "type") ?? "boolean",
                        Default = flag["default"]?.DeepClone(),
                        ExtensionPath = PiJson.Str(flag, "extensionPath") ?? extensionPath ?? "",
                    };
                    Flags.RemoveAll(f => f.Name == meta.Name);
                    Flags.Add(meta);
                }
                return null;
            }
            case "registerRenderer":
                return null;
            case "registerProvider":
            {
                if (PiJson.Obj(args, "provider") is { } provider &&
                    PiJson.Str(provider, "name") is { } providerName &&
                    PiJson.Obj(provider, "config") is { } config)
                {
                    Providers.RemoveAll(p => p.Name == providerName);
                    Providers.Add(new ExtensionProviderMetadata
                    {
                        Name = providerName,
                        Config = (JsonObject)config.DeepClone(),
                        ExtensionPath = PiJson.Str(provider, "extensionPath") ?? extensionPath ?? "",
                    });
                    TryApplyProvider(providerName, config);
                }
                return null;
            }
            case "unregisterProvider":
            {
                var providerName = Str(args, "name") ?? "";
                Providers.RemoveAll(p => p.Name == providerName);
                Session?.ModelRuntime.UnregisterDynamicProvider(providerName);
                return null;
            }
            case "registerVirtualModel":
            case "unregisterVirtualModel":
            case "registerNativeProvider":
                return null;
            case "mcpServersChanged":
            {
                if (PiJson.Arr(args, "servers") is { } servers)
                {
                    McpServers.Clear();
                    foreach (var srv in servers.OfType<JsonObject>()) McpServers.Add((JsonObject)srv.DeepClone());
                    McpServersChangedHandler?.Invoke(McpServers);
                }
                return null;
            }
            case "exec":
                return await ExecAsync(args).ConfigureAwait(false);
            case "executeTool":
            {
                if (Session is null || ExecuteNestedToolHandler is null)
                    return new JsonObject
                    {
                        ["toolCall"] = new JsonObject { ["type"] = "toolCall", ["id"] = (Str(args, "callerId") ?? "") + "/0", ["name"] = Str(args, "name") ?? "", ["arguments"] = new JsonObject() },
                        ["result"] = new JsonObject { ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = "Nested tool calls are not available in this context" }), ["details"] = new JsonObject() },
                        ["isError"] = true,
                    };
                var callerId = Str(args, "callerId") ?? "";
                var toolName = Str(args, "name") ?? "";
                var toolArgs = PiJson.Obj(args, "args") ?? new JsonObject();
                var parentId = Str(args, "parentToolCallId");
                return await ExecuteNestedToolHandler(callerId, toolName, parentId, toolArgs).ConfigureAwait(false);
            }
            case "compact":
            {
                if (Session is null) return null;
                var result = await Session.CompactAsync(Str(args, "customInstructions")).ConfigureAwait(false);
                return new JsonObject { ["result"] = result.ToJson() };
            }
            case "waitForIdle":
            {
                if (Session is not null)
                    while (Session.IsStreaming) await Task.Delay(10).ConfigureAwait(false);
                return null;
            }
            case "abort":
                if (Session is not null) await Session.AbortAsync().ConfigureAwait(false);
                return null;
            case "shutdown":
                ShutdownRequested?.Invoke();
                return null;
            case "newSession":
                return NewSessionHandler is null ? new JsonObject { ["cancelled"] = false } : await NewSessionHandler(args).ConfigureAwait(false);
            case "fork":
                return ForkHandler is null ? new JsonObject { ["cancelled"] = false } : await ForkHandler(args).ConfigureAwait(false);
            case "navigateTree":
                return NavigateTreeHandler is null ? new JsonObject { ["cancelled"] = false } : await NavigateTreeHandler(args).ConfigureAwait(false);
            case "switchSession":
                return SwitchSessionHandler is null ? new JsonObject { ["cancelled"] = false } : await SwitchSessionHandler(args).ConfigureAwait(false);
            case "reload":
                if (ReloadHandler is not null) return await ReloadHandler(args).ConfigureAwait(false);
                return new JsonObject { ["context"] = await ReloadAsync().ConfigureAwait(false) };
            default:
                return null;
        }
    }

    private static ExtensionUiDialogOptions? DialogOptions(JsonObject args)
    {
        if (args["timeout"] is JsonValue tv && tv.TryGetValue<double>(out var ms))
            return new ExtensionUiDialogOptions { TimeoutMs = ms };
        return null;
    }

    private void TryApplyProvider(string name, JsonObject config)
    {
        if (Session is null) return;
        try { Session.ModelRuntime.RegisterDynamicProvider(name, config); }
        catch (Exception ex)
        {
            ReportHostError(new ExtensionErrorInfo { ExtensionPath = Providers.FirstOrDefault(p => p.Name == name)?.ExtensionPath ?? "<unknown>", Event = "register_provider", Error = ex.Message });
        }
    }

    private void ReportHostError(ExtensionErrorInfo info)
    {
        if (ErrorHandler is not null) ErrorHandler(info);
        else Console.Error.WriteLine($"Extension error ({info.ExtensionPath}): {info.Error}");
    }

    private static ExtensionToolMetadata MetadataFromToolJson(JsonObject tool, string defaultExtensionPath) => new()
    {
        ExtensionPath = PiJson.Str(tool, "extensionPath") ?? defaultExtensionPath,
        Name = PiJson.Str(tool, "name") ?? "",
        Label = PiJson.Str(tool, "label") ?? PiJson.Str(tool, "name") ?? "",
        Description = PiJson.Str(tool, "description") ?? "",
        PromptSnippet = PiJson.Str(tool, "promptSnippet"),
        PromptGuidelines = PiJson.Arr(tool, "promptGuidelines")?.OfType<JsonValue>().Select(v => v.TryGetValue<string>(out var s) ? s : null).Where(s => s is not null).Cast<string>().ToList() ?? [],
        Parameters = PiJson.Obj(tool, "parameters") is { } p ? (JsonObject)p.DeepClone() : new JsonObject { ["type"] = "object", ["properties"] = new JsonObject() },
        OutputSchema = tool["outputSchema"]?.DeepClone(),
        Exposure = PiJson.Str(tool, "exposure") ?? "direct",
        DefaultActive = PiJson.Bool(tool, "defaultActive"),
        ConstrainedSampling = tool["constrainedSampling"]?.DeepClone(),
        Namespace = tool["namespace"]?.DeepClone(),
        Annotations = tool["annotations"]?.DeepClone(),
        ExecutionMode = PiJson.Str(tool, "executionMode"),
        RenderShell = PiJson.Str(tool, "renderShell"),
        HasPrepareArguments = PiJson.Bool(tool, "hasPrepareArguments") == true,
    };

    private async Task<JsonNode?> ExecAsync(JsonObject args)
    {
        var command = Str(args, "command") ?? "";
        var argv = PiJson.Arr(args, "args")?.OfType<JsonValue>().Select(v => v.TryGetValue<string>(out var s) ? s : "").ToList() ?? [];
        var options = PiJson.Obj(args, "options") ?? new JsonObject();
        var cwd = Str(options, "cwd") ?? Session?.Cwd ?? Cwd;
        var timeout = PiJson.Double(options, "timeout");
        var maxBuffer = PiJson.Long(options, "maxBuffer") ?? 256L * 1024 * 1024;
        var psi = new ProcessStartInfo
        {
            FileName = command,
            WorkingDirectory = PiPaths.ResolvePath(cwd, Session?.Cwd ?? Cwd),
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true,
            UseShellExecute = false,
        };
        foreach (var a in argv) psi.ArgumentList.Add(a);
        using var proc = Process.Start(psi) ?? throw new InvalidOperationException($"Failed to start {command}");
        var stdoutTask = proc.StandardOutput.ReadToEndAsync();
        var stderrTask = proc.StandardError.ReadToEndAsync();
        var killed = false;
        var truncated = false;
        if (timeout is > 0)
        {
            var completed = await Task.WhenAny(Task.WhenAll(stdoutTask, stderrTask), Task.Delay(TimeSpan.FromMilliseconds(Math.Min(timeout.Value, int.MaxValue)))).ConfigureAwait(false);
            if (completed != Task.WhenAll(stdoutTask, stderrTask))
            {
                killed = true;
                try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); } catch { }
            }
        }
        try { await proc.WaitForExitAsync().ConfigureAwait(false); } catch { }
        var stdout = await stdoutTask.ConfigureAwait(false);
        var stderr = await stderrTask.ConfigureAwait(false);
        var code = killed ? 143 : proc.HasExited ? proc.ExitCode : 143;
        if (Encoding.UTF8.GetByteCount(stdout) + Encoding.UTF8.GetByteCount(stderr) > maxBuffer)
        {
            truncated = true;
            var limit = (int)Math.Min(maxBuffer, int.MaxValue);
            var combined = stdout + stderr;
            var bytes = Encoding.UTF8.GetBytes(combined);
            if (bytes.Length > limit)
            {
                var cut = Encoding.UTF8.GetString(bytes, 0, Math.Min(limit, bytes.Length));
                stdout = cut;
                stderr = "";
                code = code == 0 ? 1 : code;
            }
        }
        return new JsonObject
        {
            ["stdout"] = stdout,
            ["stderr"] = stderr,
            ["code"] = code,
            ["killed"] = killed,
            ["truncated"] = truncated,
        };
    }

    public async Task<JsonNode?> ExecuteToolAsync(
        ExtensionToolMetadata tool,
        string toolCallId,
        JsonObject args,
        ToolContext toolContext,
        Func<JsonObject, Task>? onUpdate,
        CancellationToken ct)
    {
        if (Host is null) throw new ToolException("Extension host is not running");
        var executionId = $"{toolCallId}:{Interlocked.Increment(ref _executionCounter)}";
        if (onUpdate is not null)
            _toolUpdates[executionId] = async partial => await onUpdate(partial as JsonObject ?? new JsonObject()).ConfigureAwait(false);
        using var abortReg = ct.Register(() => _ = Host.SendNotificationAsync("abortExecution", new JsonObject { ["executionId"] = executionId }));
        try
        {
            var context = BuildContextSnapshot(toolCallId);
            var result = await Host.SendRequestAsync("executeTool", new JsonObject
            {
                ["executionId"] = executionId,
                ["toolName"] = tool.Name,
                ["toolCallId"] = toolCallId,
                ["args"] = args.DeepClone(),
                ["context"] = context,
            }, ct).ConfigureAwait(false) as JsonObject ?? new JsonObject();
            return result;
        }
        finally
        {
            _toolUpdates.TryRemove(executionId, out _);
        }
    }

    public void WireSessionHooks()
    {
        if (Session is null) return;
        var session = Session;
        var previousBefore = session.BeforeToolCallHook;
        session.BeforeToolCallHook = async context =>
        {
            if (previousBefore is not null)
            {
                var previousResult = await previousBefore(context).ConfigureAwait(false);
                if (previousResult is not null) return previousResult;
            }
            var toolCall = PiJson.Obj(context, "toolCall") ?? new JsonObject();
            var args = PiJson.Obj(context, "args") ?? new JsonObject();
            var ev = new JsonObject
            {
                ["type"] = "tool_call",
                ["toolName"] = PiJson.Str(toolCall, "name") ?? "",
                ["toolCallId"] = PiJson.Str(toolCall, "id") ?? "",
                ["input"] = args.DeepClone(),
            };
            JsonObject? result;
            try
            {
                result = await EmitEventAsync(ev).ConfigureAwait(false) as JsonObject;
            }
            catch (Exception ex)
            {
                throw new ToolException(ex.Message);
            }
            if (result?["input"] is JsonObject mutated && !JsonNode.DeepEquals(mutated, args))
                context["args"] = mutated.DeepClone();
            return result?["result"] as JsonObject;
        };
        var previousAfter = session.AfterToolCallHook;
        session.AfterToolCallHook = async context =>
        {
            JsonObject? previousResult = null;
            if (previousAfter is not null)
            {
                previousResult = await previousAfter(context).ConfigureAwait(false);
            }
            var toolCall = PiJson.Obj(context, "toolCall") ?? new JsonObject();
            var args = PiJson.Obj(context, "args") ?? new JsonObject();
            var resultNode = PiJson.Obj(context, "result") ?? new JsonObject();
            var isError = PiJson.Bool(context, "isError") ?? false;
            var ev = new JsonObject
            {
                ["type"] = "tool_result",
                ["toolName"] = PiJson.Str(toolCall, "name") ?? "",
                ["toolCallId"] = PiJson.Str(toolCall, "id") ?? "",
                ["input"] = args.DeepClone(),
                ["content"] = resultNode["content"]?.DeepClone() ?? new JsonArray(),
                ["isError"] = isError,
            };
            if (resultNode.ContainsKey("details")) ev["details"] = resultNode["details"]?.DeepClone();
            if (resultNode["structuredContent"] is { } structured) ev["structuredContent"] = structured.DeepClone();
            if (resultNode["usage"] is { } usage) ev["usage"] = usage.DeepClone();
            var extensionResult = await EmitEventAsync(ev).ConfigureAwait(false) as JsonObject;
            if (previousResult is not null && extensionResult is null) return previousResult;
            if (previousResult is not null && extensionResult is not null)
            {
                var merged = (JsonObject)previousResult.DeepClone();
                foreach (var (key, value) in extensionResult)
                    if (value is not null) merged[key] = value.DeepClone();
                return merged;
            }
            return extensionResult;
        };
        session.SessionBeforeCompactHook = async (ev, ct) =>
            await EmitEventAsync(ev, ct: ct).ConfigureAwait(false) as JsonObject;
        session.SessionCompactHook = async ev => { await EmitEventAsync(ev).ConfigureAwait(false); };
        session.SessionCompactFailedHook = async ev => { await EmitEventAsync(ev).ConfigureAwait(false); };
        session.SessionBeforeTreeHook = async (ev, ct) =>
            await EmitEventAsync(ev, ct: ct).ConfigureAwait(false) as JsonObject;
        session.SessionTreeHook = async ev => { await EmitEventAsync(ev).ConfigureAwait(false); };
    }

    public async ValueTask DisposeAsync()
    {
        if (Host is not null)
        {
            await Host.DisposeAsync().ConfigureAwait(false);
            Host = null;
        }
    }
}

public sealed class ExtensionTool : ITool
{
    private readonly ExtensionRunner _runner;
    private readonly ExtensionToolMetadata _meta;

    public ExtensionTool(ExtensionRunner runner, ExtensionToolMetadata metadata)
    {
        _runner = runner;
        _meta = metadata;
    }

    public ExtensionRunner Runner => _runner;
    public ExtensionToolMetadata Metadata => _meta;
    public string Name => _meta.Name;
    public string? Label => _meta.Label;
    public string? PromptSnippet => _meta.PromptSnippet;
    public IReadOnlyList<string> PromptGuidelines => _meta.PromptGuidelines;
    public string Exposure => _meta.Exposure;
    public bool DefaultActive => _meta.DefaultActive ?? (_meta.Exposure is "direct" or "model-only");
    public JsonObject Declaration
    {
        get
        {
            var o = new JsonObject
            {
                ["name"] = _meta.Name,
                ["description"] = _meta.Description,
                ["parameters"] = _meta.Parameters.DeepClone(),
            };
            if (_meta.ConstrainedSampling is not null && !(_meta.ConstrainedSampling is JsonValue cv && cv.TryGetValue<bool>(out var b) && !b))
                o["constrainedSampling"] = _meta.ConstrainedSampling.DeepClone();
            return o;
        }
    }

    public async Task<JsonObject> PrepareArgumentsAsync(JsonObject args, CancellationToken ct)
    {
        if (!_meta.HasPrepareArguments) return args;
        try
        {
            return await _runner.PrepareToolArgumentsAsync(_meta.Name, args, ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            throw new ToolException(ex.Message);
        }
    }

    public async Task<ToolResult> ExecuteAsync(string toolCallId, JsonObject args, ToolContext ctx, Func<JsonObject, Task>? onUpdate, CancellationToken ct)
    {
        var response = await _runner.ExecuteToolAsync(_meta, toolCallId, args, ctx, onUpdate, ct).ConfigureAwait(false) as JsonObject;
        if (response is null) throw new ToolException("Extension tool returned no response");
        if (PiJson.Str(response, "error") is { } error) throw new ToolException(error);
        var result = PiJson.Obj(response, "result") ?? new JsonObject();
        var contentNode = result["content"] as JsonArray;
        var content = contentNode is not null ? (JsonArray)contentNode.DeepClone() : new JsonArray();
        JsonNode? details = null;
        if (result.ContainsKey("details")) details = result["details"]?.DeepClone();
        JsonNode? structured = result.ContainsKey("structuredContent") ? result["structuredContent"]?.DeepClone() : null;
        JsonObject? usage = result["usage"] is JsonObject u ? (JsonObject)u.DeepClone() : null;
        var isError = PiJson.Bool(result, "isError") == true;
        var explicitIsError = result.ContainsKey("isError");
        var terminate = PiJson.Bool(result, "terminate") == true;
        return new ToolResult
        {
            Content = content,
            Details = details,
            StructuredContent = structured,
            Usage = usage,
            IsError = isError,
            ExplicitIsError = explicitIsError,
            Terminate = terminate,
        };
    }
}
