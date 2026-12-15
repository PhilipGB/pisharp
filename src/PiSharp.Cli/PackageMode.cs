using System.Diagnostics;
using System.Text.Json.Nodes;
using PiSharp.Core.Config;
using PiSharp.Core.Json;
using PiSharp.Core.Paths;

namespace PiSharp.Cli;

public static class PackageMode
{
    private static string Usage(string command) => command switch
    {
        "install" => "pi install <source> [-l] [--approve|--no-approve]",
        "remove" => "pi remove <source> [-l] [--approve|--no-approve]",
        "update" => "pi update [source|self|pi] [--self|--extensions|--models|--all] [--extension <source>] [--approve|--no-approve] [--force]",
        "list" => "pi list [--approve|--no-approve]",
        _ => "pi config [-l] [--approve|--no-approve]",
    };

    private static string Help(string command) => command switch
    {
        "install" => $"""
Usage:
  {Usage("install")}

Install a package and add it to settings.

Options:
  -l, --local       Install project-locally (.pi/settings.json)
  -a, --approve     Trust project-local files for this command
  -na, --no-approve Ignore project-local files for this command

Examples:
  pi install npm:@foo/bar
  pi install git:github.com/user/repo
  pi install git:git@github.com:user/repo
  pi install https://github.com/user/repo
  pi install ssh://git@github.com/user/repo
  pi install ./local/path

""",
        "remove" => $"""
Usage:
  {Usage("remove")}

Remove a package and its source from settings.
Alias: pi uninstall <source> [-l]

Options:
  -l, --local       Remove from project settings (.pi/settings.json)
  -a, --approve     Trust project-local files for this command
  -na, --no-approve Ignore project-local files for this command

Examples:
  pi remove npm:@foo/bar
  pi uninstall npm:@foo/bar

""",
        "update" => $"""
Usage:
  {Usage("update")}

Update pi, installed packages, or model catalogs.

Options:
  --self                  Update pi only (default when no target is given)
  --extensions            Update installed packages only
  --models                Refresh model catalogs only
  --all                   Update pi and installed packages
  --extension <source>    Update one package only
  -a, --approve           Trust project-local files for this command
  -na, --no-approve       Ignore project-local files for this command
  --force                 Reinstall pi even if the current version is latest

Short forms:
  pi update                Update pi only
  pi update --all          Update pi and all extensions
  pi update --models       Refresh model catalogs only
  pi update <source>       Update one package
  pi update pi             Update pi only (self works as alias to pi)

""",
        "list" => $"""
Usage:
  {Usage("list")}

List installed packages from user and project settings.

Options:
  -a, --approve      Trust project-local files for this command
  -na, --no-approve  Ignore project-local files for this command

""",
        _ => $"""
Usage:
  pi config [-l] [--approve|--no-approve]

Open the resource configuration TUI to enable or disable package resources.
Without -l, starts in global settings (~/.pi/agent/settings.json).
Press Tab in the TUI to switch between global and project-local modes.

Options:
  -l, --local       Edit project overrides (.pi/settings.json)
  -a, --approve     Trust project-local files for this command with -l
  -na, --no-approve Ignore project-local files for this command with -l

"""
    };

    private sealed class Options
    {
        public string Command = "";
        public string? Source;
        public string? UpdateTarget;
        public bool ShowExtensionsSkippedNote;
        public bool Local;
        public bool Force;
        public bool? TrustOverride;
        public bool Help;
        public string? InvalidOption;
        public string? InvalidArgument;
        public string? MissingOptionValue;
        public string? ConflictingOptions;
    }

    private static Options? Parse(string[] args)
    {
        var rawCommand = args[0];
        var command = rawCommand == "uninstall" ? "remove" : rawCommand;
        if (command is not ("install" or "remove" or "update" or "list")) return null;
        var o = new Options { Command = command };
        bool self = false, extensions = false, models = false, all = false;
        string? extensionSource = null;
        var rest = args.Skip(1).ToArray();
        for (var index = 0; index < rest.Length; index++)
        {
            var arg = rest[index];
            if (arg is "-h" or "--help") { o.Help = true; continue; }
            if (arg is "-l" or "--local")
            {
                if (command is "install" or "remove") o.Local = true;
                else o.InvalidOption ??= arg;
                continue;
            }
            if (arg == "--self")
            {
                if (command == "update") self = true; else o.InvalidOption ??= arg;
                continue;
            }
            if (arg == "--extensions")
            {
                if (command == "update") extensions = true; else o.InvalidOption ??= arg;
                continue;
            }
            if (arg == "--models")
            {
                if (command == "update") models = true; else o.InvalidOption ??= arg;
                continue;
            }
            if (arg == "--all")
            {
                if (command == "update") all = true; else o.InvalidOption ??= arg;
                continue;
            }
            if (arg is "--approve" or "-a") { o.TrustOverride = true; continue; }
            if (arg is "--no-approve" or "-na") { o.TrustOverride = false; continue; }
            if (arg == "--force")
            {
                if (command == "update") o.Force = true; else o.InvalidOption ??= arg;
                continue;
            }
            if (arg == "--extension")
            {
                if (command != "update") { o.InvalidOption ??= arg; continue; }
                var value = index + 1 < rest.Length ? rest[index + 1] : null;
                if (string.IsNullOrEmpty(value) || value.StartsWith('-')) o.MissingOptionValue ??= arg;
                else if (extensionSource is not null) { o.ConflictingOptions ??= "--extension can only be provided once"; index++; }
                else { extensionSource = value; index++; }
                continue;
            }
            if (arg.StartsWith('-')) { o.InvalidOption ??= arg; continue; }
            if (o.Source is null) o.Source = arg; else o.InvalidArgument ??= arg;
        }
        if (command == "update")
        {
            if (all && (self || extensions || models || extensionSource is not null))
                o.ConflictingOptions ??= "--all cannot be combined with --self, --extensions, --models, or --extension";
            if (all && o.Source is not null)
                o.ConflictingOptions ??= "--all cannot be combined with a positional source";
            if (models)
            {
                if (self || extensions || all || extensionSource is not null)
                    o.ConflictingOptions ??= "--models cannot be combined with --self, --extensions, --all, or --extension";
                if (o.Source is not null) o.ConflictingOptions ??= "--models cannot be combined with a positional source";
                o.UpdateTarget = "models";
            }
            else if (extensionSource is not null)
            {
                if (self || extensions || all) o.ConflictingOptions ??= "--extension cannot be combined with --self, --extensions, or --all";
                if (o.Source is not null) o.ConflictingOptions ??= "--extension cannot be combined with a positional source";
                o.UpdateTarget = "extension";
            }
            else if (o.Source is not null)
            {
                if (o.Source is "self" or "pi")
                {
                    o.UpdateTarget = extensions ? "all" : "self";
                }
                else
                {
                    if (extensions || self || all)
                        o.ConflictingOptions ??= "positional update targets cannot be combined with --self, --extensions, or --all";
                    o.UpdateTarget = "extension";
                }
            }
            else if (all) o.UpdateTarget = "all";
            else if (self && extensions) o.UpdateTarget = "all";
            else if (self) o.UpdateTarget = "self";
            else if (extensions) o.UpdateTarget = "extensions";
            else { o.UpdateTarget = "self"; o.ShowExtensionsSkippedNote = true; }
        }
        return o;
    }

    private static void WriteSettingsErrors(SettingsManager manager, string context)
    {
        foreach (var diagnostic in manager.Diagnostics)
            Console.Error.WriteLine($"Warning ({context}, global settings): {diagnostic}");
    }

    private static bool ResolveTrust(string cwd, string agentDir, bool? overrideTrust)
    {
        var bootstrap = SettingsManager.Create(cwd, agentDir, projectTrusted: false);
        var defaultTrust = PiJson.Str(bootstrap.Global, "defaultProjectTrust") is "always" or "never"
            ? PiJson.Str(bootstrap.Global, "defaultProjectTrust") : "ask";
        return ProjectTrust.Resolve(cwd, agentDir, overrideTrust, defaultTrust, Console.IsInputRedirected == false && Console.IsOutputRedirected == false);
    }

    private static string? FindExecutable(string name)
    {
        var path = Environment.GetEnvironmentVariable("PATH") ?? "";
        foreach (var dir in path.Split(Path.PathSeparator))
        {
            if (string.IsNullOrEmpty(dir)) continue;
            var candidate = Path.Combine(dir, name);
            if (File.Exists(candidate)) return candidate;
        }
        return null;
    }

    private static async Task<(int Code, string Stdout, string Stderr)> RunProcessAsync(string file, IEnumerable<string> args, string? cwd = null)
    {
        var psi = new ProcessStartInfo { FileName = file, RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = true, UseShellExecute = false, CreateNoWindow = true };
        if (cwd is not null) psi.WorkingDirectory = cwd;
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var process = Process.Start(psi) ?? throw new InvalidOperationException($"Could not start {file}");
        process.StandardInput.Close();
        var stdoutTask = process.StandardOutput.ReadToEndAsync();
        var stderrTask = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        return (process.ExitCode, await stdoutTask, await stderrTask);
    }

    private static string InstallRoot(string cwd, string agentDir, bool local, string type) =>
        local ? Path.Combine(PiPaths.ResolvePath(cwd), ".pi", type) : Path.Combine(PiPaths.ResolvePath(agentDir), type);

    private static string NpmModulePath(PackageSource parsed, string root) =>
        Path.Combine(root, "node_modules", parsed.NpmName!.Replace('/', Path.DirectorySeparatorChar));

    private static async Task InstallSourceAsync(PackageSource parsed, string cwd, string agentDir, bool local)
    {
        if (parsed.Type == "local")
        {
            var resolved = ResolveLocal(parsed.Path ?? "", cwd);
            if (!File.Exists(resolved) && !Directory.Exists(resolved))
                throw new InvalidOperationException($"Path does not exist: {resolved}");
            return;
        }
        if (parsed.Type == "npm")
        {
            var root = InstallRoot(cwd, agentDir, local, "npm");
            Directory.CreateDirectory(root);
            var pkgJson = Path.Combine(root, "package.json");
            if (!File.Exists(pkgJson))
                File.WriteAllText(pkgJson, PiJson.Stringify(new JsonObject { ["name"] = "pi-extensions", ["private"] = true }, indented: true));
            var gitignore = Path.Combine(root, ".gitignore");
            if (!File.Exists(gitignore)) File.WriteAllText(gitignore, "*\n!.gitignore\n");
            var npm = FindExecutable("npm") ?? throw new InvalidOperationException("npm is not available");
            var result = await RunProcessAsync(npm, ["install", parsed.NpmSpec ?? "", "--prefix", root, "--legacy-peer-deps", "--no-audit", "--no-fund"], cwd);
            if (result.Code != 0) throw new InvalidOperationException(result.Stderr.Trim() is { Length: > 0 } err ? err : $"npm install exited with code {result.Code}");
            return;
        }
        if (parsed.Type == "git")
        {
            var root = InstallRoot(cwd, agentDir, local, "git");
            Directory.CreateDirectory(root);
            var gitignore = Path.Combine(root, ".gitignore");
            if (!File.Exists(gitignore)) File.WriteAllText(gitignore, "*\n!.gitignore\n");
            var target = GitInstallPath(parsed, root);
            var git = FindExecutable("git") ?? throw new InvalidOperationException("git is not available");
            if (!Directory.Exists(target))
            {
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                var clone = await RunProcessAsync(git, ["clone", parsed.GitRepo ?? "", target], cwd);
                if (clone.Code != 0) throw new InvalidOperationException(clone.Stderr.Trim());
            }
            else if (parsed.GitRef is { Length: > 0 } gitRef)
            {
                var fetch = await RunProcessAsync(git, ["fetch", "origin", gitRef], target);
                if (fetch.Code != 0) throw new InvalidOperationException(fetch.Stderr.Trim());
                var checkout = await RunProcessAsync(git, ["checkout", "FETCH_HEAD"], target);
                if (checkout.Code != 0) throw new InvalidOperationException(checkout.Stderr.Trim());
            }
            return;
        }
        throw new InvalidOperationException($"Unsupported install source: {parsed.Raw}");
    }

    private static async Task RemoveSourceAsync(PackageSource parsed, string cwd, string agentDir, bool local)
    {
        if (parsed.Type == "local") return;
        if (parsed.Type == "npm")
        {
            var root = InstallRoot(cwd, agentDir, local, "npm");
            if (!Directory.Exists(root)) return;
            var npm = FindExecutable("npm") ?? throw new InvalidOperationException("npm is not available");
            var result = await RunProcessAsync(npm, ["uninstall", parsed.NpmName ?? "", "--prefix", root, "--legacy-peer-deps", "--no-audit", "--no-fund"], cwd);
            if (result.Code != 0) throw new InvalidOperationException(result.Stderr.Trim());
            return;
        }
        if (parsed.Type == "git")
        {
            var root = InstallRoot(cwd, agentDir, local, "git");
            var target = GitInstallPath(parsed, root);
            if (Directory.Exists(target)) Directory.Delete(target, recursive: true);
            return;
        }
    }

    private static string GitInstallPath(PackageSource parsed, string root)
    {
        var repo = (parsed.GitRepo ?? "").Replace(".git", "");
        string host, path;
        if (repo.StartsWith("https://", StringComparison.Ordinal) || repo.StartsWith("http://", StringComparison.Ordinal))
        {
            var uri = new Uri(repo);
            host = uri.Host;
            path = uri.AbsolutePath.Trim('/');
        }
        else if (repo.StartsWith("ssh://", StringComparison.Ordinal) && Uri.TryCreate(repo, UriKind.Absolute, out var suri))
        {
            host = suri.Host;
            path = suri.AbsolutePath.Trim('/');
        }
        else if (repo.Contains('@') && repo.Contains(':'))
        {
            var at = repo.IndexOf('@');
            var colon = repo.IndexOf(':', at + 1);
            host = repo[(at + 1)..colon];
            path = repo[(colon + 1)..].Trim('/');
        }
        else
        {
            var slash = repo.IndexOf('/');
            host = slash > 0 ? repo[..slash] : repo;
            path = slash > 0 ? repo[(slash + 1)..] : "";
        }
        if (path.EndsWith(".git", StringComparison.Ordinal)) path = path[..^4];
        return Path.Combine(root, host, path.Replace('/', Path.DirectorySeparatorChar));
    }

    private static string ResolveLocal(string path, string cwd)
    {
        if (path == "~") path = PiPaths.HomeDirectory;
        else if (path.StartsWith("~/")) path = Path.Combine(PiPaths.HomeDirectory, path[2..]);
        return PiPaths.ResolvePath(path, cwd);
    }

    private static string? InstalledPath(string source, string scope, string cwd, string agentDir)
    {
        var parsed = PackageSource.Parse(source);
        if (parsed.Type == "local")
        {
            var baseDir = scope == "project" ? Path.Combine(PiPaths.ResolvePath(cwd), ".pi") : PiPaths.ResolvePath(agentDir);
            var resolved = ResolveLocal(parsed.Path ?? "", baseDir);
            return File.Exists(resolved) || Directory.Exists(resolved) ? resolved : null;
        }
        if (parsed.Type == "npm")
        {
            var root = InstallRoot(cwd, agentDir, scope == "project", "npm");
            var path = NpmModulePath(parsed, root);
            return Directory.Exists(path) ? path : null;
        }
        if (parsed.Type == "git")
        {
            var root = InstallRoot(cwd, agentDir, scope == "project", "git");
            var path = GitInstallPath(parsed, root);
            return Directory.Exists(path) ? path : null;
        }
        return null;
    }

    private static List<(string Source, string Scope, bool Filtered)> ConfiguredPackages(SettingsManager settings)
    {
        var list = new List<(string Source, string Scope, bool Filtered)>();
        static void AddScope(JsonObject root, string scope, List<(string, string, bool)> list)
        {
            if (root["packages"] is not JsonArray arr) return;
            foreach (var pkg in arr)
            {
                var source = pkg is JsonValue v && v.TryGetValue<string>(out var s) ? s : PiJson.Str(pkg as JsonObject, "source");
                if (source is not null) list.Add((source, scope, pkg is JsonObject));
            }
        }
        AddScope(settings.Global, "user", list);
        AddScope(settings.Project, "project", list);
        return list;
    }

    private static List<(string Source, string Scope)> AllRawPackages(string cwd, string agentDir, bool projectTrusted)
    {
        var list = new List<(string Source, string Scope)>();
        static void Add(string path, string scope, List<(string, string)> list)
        {
            if (!File.Exists(path)) return;
            try
            {
                var root = PackageSettings.ReadRaw(path);
                if (root["packages"] is not JsonArray arr) return;
                foreach (var pkg in arr)
                {
                    var source = pkg is JsonValue v && v.TryGetValue<string>(out var s) ? s : PiJson.Str(pkg as JsonObject, "source");
                    if (source is not null) list.Add((source, scope));
                }
            }
            catch { }
        }
        Add(PackageSettings.SettingsPath(cwd, agentDir, false), "user", list);
        if (projectTrusted) Add(PackageSettings.SettingsPath(cwd, agentDir, true), "project", list);
        return list;
    }

    private static string? SuggestPackage(string source, IEnumerable<string> configured)
    {
        static int Distance(string a, string b)
        {
            var prev = Enumerable.Range(0, b.Length + 1).ToArray();
            for (var i = 1; i <= a.Length; i++)
            {
                var cur = new int[b.Length + 1]; cur[0] = i;
                for (var j = 1; j <= b.Length; j++)
                    cur[j] = Math.Min(Math.Min(prev[j] + 1, cur[j - 1] + 1), prev[j - 1] + (a[i - 1] == b[j - 1] ? 0 : 1));
                prev = cur;
            }
            return prev[b.Length];
        }
        var trimmed = source.Trim();
        string? best = null; var bestDistance = int.MaxValue;
        foreach (var candidate in configured)
        {
            var d = Distance(trimmed, candidate.Trim());
            if (d <= 3 && d < bestDistance) { best = candidate; bestDistance = d; }
        }
        return best;
    }

    public static async Task<int?> HandleAsync(string[] args)
    {
        if (args.Length == 0) return null;
        if (args[0] == "config")
        {
            var rest = args.Skip(1).ToArray();
            if (rest.Contains("-h") || rest.Contains("--help")) { Console.Out.WriteLine(Help("config")); return 0; }
            foreach (var arg in rest)
            {
                if (arg is "-l" or "--local" or "-a" or "--approve" or "-na" or "--no-approve") continue;
                if (arg.StartsWith('-'))
                {
                    Console.Error.WriteLine($"Unknown option {arg} for \"config\".");
                    Console.Error.WriteLine("Use \"pi --help\" or \"pi config [-l] [--approve|--no-approve]\".");
                    return 1;
                }
                Console.Error.WriteLine($"Unexpected argument {arg}.");
                Console.Error.WriteLine("Usage: pi config [-l] [--approve|--no-approve]");
                return 1;
            }
            Console.Error.WriteLine("Project is not trusted. Use --approve to modify local resource config.");
            return 1;
        }
        var options = Parse(args);
        if (options is null) return null;
        if (options.Help) { Console.Out.WriteLine(Help(options.Command)); return 0; }
        if (options.InvalidOption is not null)
        {
            Console.Error.WriteLine($"Unknown option {options.InvalidOption} for \"{options.Command}\".");
            Console.Error.WriteLine($"Use \"pi --help\" or \"{Usage(options.Command)}\".");
            return 1;
        }
        if (options.MissingOptionValue is not null)
        {
            Console.Error.WriteLine($"Missing value for {options.MissingOptionValue}.");
            Console.Error.WriteLine($"Usage: {Usage(options.Command)}");
            return 1;
        }
        if (options.InvalidArgument is not null)
        {
            Console.Error.WriteLine($"Unexpected argument {options.InvalidArgument}.");
            Console.Error.WriteLine($"Usage: {Usage(options.Command)}");
            return 1;
        }
        if (options.ConflictingOptions is not null)
        {
            Console.Error.WriteLine(options.ConflictingOptions);
            Console.Error.WriteLine($"Usage: {Usage(options.Command)}");
            return 1;
        }
        if (options.Command is "install" or "remove" && options.Source is null)
        {
            Console.Error.WriteLine($"Missing {options.Command} source.");
            Console.Error.WriteLine($"Usage: {Usage(options.Command)}");
            return 1;
        }
        if (options.Command == "update" && options.UpdateTarget == "models")
        {
            Console.Error.WriteLine("Error: Model catalog refresh is not available offline.");
            return 1;
        }

        var cwd = Environment.CurrentDirectory;
        var agentDir = PiPaths.GetAgentDir();
        var trust = ResolveTrust(cwd, agentDir, options.TrustOverride);
        var settings = SettingsManager.Create(cwd, agentDir, trust);
        WriteSettingsErrors(settings, "package command");
        if (!trust && (options.Command is "install" or "remove") && options.Local)
        {
            Console.Error.WriteLine("Project is not trusted. Use --approve to modify local package config.");
            return 1;
        }
        try
        {
            switch (options.Command)
            {
                case "install":
                {
                    var source = options.Source!;
                    var parsed = PackageSource.Parse(source);
                    Console.Out.WriteLine($"Installing {source}...");
                    await InstallSourceAsync(parsed, cwd, agentDir, options.Local);
                    PackageSettings.AddSource(cwd, agentDir, source, options.Local);
                    Console.Out.WriteLine($"Installed {source}");
                    return 0;
                }
                case "remove":
                {
                    var source = options.Source!;
                    var parsed = PackageSource.Parse(source);
                    Console.Out.WriteLine($"Removing {source}...");
                    await RemoveSourceAsync(parsed, cwd, agentDir, options.Local);
                    if (!PackageSettings.RemoveSource(cwd, agentDir, source, options.Local))
                    {
                        Console.Error.WriteLine($"No matching package found for {source}");
                        return 1;
                    }
                    Console.Out.WriteLine($"Removed {source}");
                    return 0;
                }
                case "list":
                {
                    var configured = ConfiguredPackages(settings);
                    if (configured.Count == 0)
                    {
                        Console.Out.WriteLine("No packages installed.");
                        return 0;
                    }
                    var user = configured.Where(p => p.Scope == "user").ToList();
                    var project = configured.Where(p => p.Scope == "project").ToList();
                    void Format((string Source, string Scope, bool Filtered) pkg)
                    {
                        Console.Out.WriteLine($"  {(pkg.Filtered ? $"{pkg.Source} (filtered)" : pkg.Source)}");
                        var installed = InstalledPath(pkg.Source, pkg.Scope, cwd, agentDir);
                        if (installed is not null) Console.Out.WriteLine($"    {installed}");
                    }
                    if (user.Count > 0)
                    {
                        Console.Out.WriteLine("User packages:");
                        foreach (var pkg in user) Format(pkg);
                    }
                    if (project.Count > 0)
                    {
                        if (user.Count > 0) Console.Out.WriteLine();
                        Console.Out.WriteLine("Project packages:");
                        foreach (var pkg in project) Format(pkg);
                    }
                    return 0;
                }
                case "update":
                {
                    if (options.ShowExtensionsSkippedNote)
                        Console.Out.WriteLine("Extensions are skipped. Run pi update --extensions to update extensions.");
                    if (options.UpdateTarget is "extensions" or "all" or "extension")
                    {
                        var updateSource = options.UpdateTarget == "extension" ? options.Source : null;
                        // Local packages and offline mode do not update installed package contents.
                        if (updateSource is not null)
                        {
                            var all = AllRawPackages(cwd, agentDir, trust);
                            var inputIdentity = InputIdentity(updateSource, cwd);
                            var match = all.Any(p => p.Source == updateSource || PackageIdentity(p.Source, p.Scope, cwd, agentDir) == inputIdentity);
                            if (!match && options.UpdateTarget == "extension")
                            {
                                var suggestion = SuggestPackage(updateSource, all.Select(p => p.Source));
                                throw new InvalidOperationException($"No matching package found for {updateSource}{(suggestion is not null ? $". Did you mean {suggestion}?" : "")}");
                            }
                        }
                        if (Environment.GetEnvironmentVariable("PI_OFFLINE") == "1")
                            Console.Out.WriteLine("Skipped package updates (offline mode)");
                        else
                        {
                            Console.Out.WriteLine(updateSource is not null ? $"{updateSource} is already up to date" : "Packages are already up to date");
                        }
                    }
                    if (options.UpdateTarget is "all" or "self")
                    {
                        if (options.UpdateTarget == "self")
                        {
                            Console.Error.WriteLine("error: pi cannot self-update this installation.");
                            return 1;
                        }
                    }
                    return 0;
                }
            }
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"Error: {ex.Message}");
            return 1;
        }
        return 0;
    }

    private static string PackageIdentity(string source, string scope, string cwd, string agentDir)
    {
        var parsed = PackageSource.Parse(source);
        if (parsed.Type == "local")
        {
            var baseDir = scope == "project" ? Path.Combine(PiPaths.ResolvePath(cwd), ".pi") : PiPaths.ResolvePath(agentDir);
            return "local:" + PiPaths.ComparisonKey(ResolveLocal(parsed.Path ?? "", baseDir));
        }
        if (parsed.Type == "npm") return "npm:" + parsed.NpmName;
        return "git:" + parsed.GitRepo;
    }

    private static string InputIdentity(string source, string cwd)
    {
        var parsed = PackageSource.Parse(source);
        if (parsed.Type == "local") return "local:" + PiPaths.ComparisonKey(ResolveLocal(parsed.Path ?? "", cwd));
        if (parsed.Type == "npm") return "npm:" + parsed.NpmName;
        return "git:" + parsed.GitRepo;
    }
}
