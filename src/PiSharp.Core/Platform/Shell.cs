using System.Diagnostics;
using System.Text.RegularExpressions;

namespace PiSharp.Core.Platform;

public sealed class ShellConfig
{
    public required string Shell { get; init; }
    public required List<string> Args { get; init; }
    public string? CommandTransport { get; init; }
}

public sealed record SpawnSyncResult(int? Status, string? Stdout, Exception? Error = null);

public static class ShellResolver
{
    public const string ShellCommandEnvVar = "PI_BASH_COMMAND";
    public static readonly string[] PowerShellArgs = ["-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-Command"];
    public const string WindowsEnvCommandRunner =
        ": \"${PI_BASH_COMMAND?pi: the command was not passed in PI_BASH_COMMAND}\"; eval -- \"unset PI_BASH_COMMAND; $PI_BASH_COMMAND\"";
    public const string Utf8OutputPrefix = "try { [Console]::OutputEncoding=[System.Text.Encoding]::UTF8 } catch {}\n";
    public const string WindowsPowerShellExitSuffix =
        "\n;\nif ($?) { exit 0 }\nif (($LASTEXITCODE -eq 0) -and (\"$($Error[0].FullyQualifiedErrorId)\" -like \"NativeCommandError*\")) { exit 0 }\nexit 1";

    private static string? Env(IReadOnlyDictionary<string, string?>? env, string key)
    {
        if (env is not null) return env.TryGetValue(key, out var v) ? v : null;
        return Environment.GetEnvironmentVariable(key);
    }

    private static string Win32Join(params string[] parts)
    {
        var result = "";
        foreach (var part in parts)
        {
            if (string.IsNullOrEmpty(part)) continue;
            if (result.Length == 0) { result = part; continue; }
            if (result.EndsWith('\\') || part.StartsWith('\\')) result += part;
            else result += "\\" + part;
        }
        return result;
    }

    private static string Win32Normalize(string path)
    {
        var p = path.Replace('/', '\\');
        // collapse duplicated separators except UNC prefix
        var prefix = p.StartsWith("\\\\", StringComparison.Ordinal) ? "\\\\" : "";
        var body = prefix.Length > 0 ? p[2..] : p;
        body = Regex.Replace(body, @"\\+", "\\");
        return prefix + body;
    }

    private static bool IsLegacyWslBashPath(string path, IReadOnlyDictionary<string, string?>? env)
    {
        var normalized = Win32Normalize(path).ToLowerInvariant();
        var systemRoot = Env(env, "SystemRoot");
        if (!string.IsNullOrEmpty(systemRoot))
        {
            if (!Regex.IsMatch(systemRoot, @"^[a-z]:[\\/]", RegexOptions.IgnoreCase)) return false;
            return new[] { "System32", "Sysnative" }
                .Select(dir => Win32Join(systemRoot, dir, "bash.exe").ToLowerInvariant())
                .Contains(normalized);
        }
        return Regex.IsMatch(normalized, @"^[a-z]:\\windows\\(?:system32|sysnative)\\bash\.exe$");
    }

    private static bool IsWindowsBashPath(string path)
    {
        var p = Win32Normalize(path).ToLowerInvariant();
        var parts = p.Split('\\').ToList();
        if (parts.Count == 0) return false;
        var name = parts[^1];
        parts.RemoveAt(parts.Count - 1);
        return (name == "bash.exe" || name == "bash") && !parts.Contains("windowsapps");
    }

    private static ShellConfig GetBashShellConfig(string shell, string platform, IReadOnlyDictionary<string, string?>? env)
    {
        if (IsLegacyWslBashPath(shell, env))
            return new ShellConfig { Shell = shell, Args = ["-s"], CommandTransport = "stdin" };
        if (platform == "win32" && IsWindowsBashPath(shell))
            return new ShellConfig { Shell = shell, Args = ["-c", WindowsEnvCommandRunner], CommandTransport = "env" };
        return new ShellConfig { Shell = shell, Args = ["-c"] };
    }

    public static SpawnSyncResult DefaultSpawnSync(string command, string[] args, int timeoutMs = 5000)
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = command,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                RedirectStandardInput = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            foreach (var arg in args) psi.ArgumentList.Add(arg);
            using var proc = Process.Start(psi);
            if (proc is null) return new SpawnSyncResult(null, null, new Exception($"spawn {command} failed"));
            var stdout = proc.StandardOutput.ReadToEnd();
            if (!proc.WaitForExit(timeoutMs))
            {
                try { proc.Kill(true); } catch { }
                return new SpawnSyncResult(null, null, new TimeoutException("spawn timeout"));
            }
            return new SpawnSyncResult(proc.ExitCode, stdout);
        }
        catch (Exception ex) { return new SpawnSyncResult(null, null, ex); }
    }

    public static bool DefaultPathExists(string path)
    {
        try
        {
            // Match access(F_OK): File.Exists/Directory.Exists suffices for regular files and symlinks.
            return File.Exists(path) || Directory.Exists(path);
        }
        catch { return false; }
    }

    private static string? FindExecutableOnPath(
        string executable, string platform, Func<string, bool> pathExists, Func<string, string[], SpawnSyncResult> spawnSync)
    {
        if (platform == "win32")
        {
            var res = spawnSync("where", [executable]);
            if (res.Status == 0 && !string.IsNullOrEmpty(res.Stdout))
            {
                var first = res.Stdout.Trim().Split('\n').Select(x => x.TrimEnd('\r')).FirstOrDefault();
                if (!string.IsNullOrEmpty(first) && pathExists(first)) return first;
            }
            return null;
        }
        else
        {
            var res = spawnSync("which", [executable]);
            if (res.Status == 0 && !string.IsNullOrEmpty(res.Stdout))
            {
                var first = res.Stdout.Trim().Split('\n').Select(x => x.TrimEnd('\r')).FirstOrDefault();
                if (!string.IsNullOrEmpty(first)) return first;
            }
            return null;
        }
    }

    private const string GitForWindowsShellSuffix = @"usr\bin\sh.exe";

    private static string? FindGitBashOfGitOnPath(
        string platform, Func<string, bool> pathExists, Func<string, string[], SpawnSyncResult> spawnSync)
    {
        var git = FindExecutableOnPath("git.exe", platform, pathExists, spawnSync);
        if (git is null) return null;
        var result = spawnSync(git, ["var", "GIT_SHELL_PATH"]);
        if (result.Status != 0 || string.IsNullOrEmpty(result.Stdout)) return null;
        var gitShell = Win32Normalize(result.Stdout.Trim());
        if (!gitShell.ToLowerInvariant().EndsWith("\\" + GitForWindowsShellSuffix, StringComparison.Ordinal)) return null;
        var root = gitShell[..^GitForWindowsShellSuffix.Length];
        var bash = Win32Join(root, "bin", "bash.exe");
        return pathExists(bash) ? bash : null;
    }

    public static ShellConfig GetShellConfig(
        string? customShellPath = null,
        string? platform = null,
        IReadOnlyDictionary<string, string?>? env = null,
        Func<string, bool>? pathExists = null,
        Func<string, string[], SpawnSyncResult>? spawnSync = null)
    {
        var p = platform ?? PlatformPaths.HostPlatform;
        pathExists ??= DefaultPathExists;
        spawnSync ??= (cmd, args) => DefaultSpawnSync(cmd, args);
        if (!string.IsNullOrEmpty(customShellPath))
        {
            if (pathExists(customShellPath)) return GetBashShellConfig(customShellPath, p, env);
            throw new InvalidOperationException($"Custom shell path not found: {customShellPath}");
        }
        if (p == "win32")
        {
            var paths = new List<string>();
            var programFiles = Env(env, "ProgramFiles");
            if (!string.IsNullOrEmpty(programFiles)) paths.Add($"{programFiles}\\Git\\bin\\bash.exe");
            var programFilesX86 = Env(env, "ProgramFiles(x86)");
            if (!string.IsNullOrEmpty(programFilesX86)) paths.Add($"{programFilesX86}\\Git\\bin\\bash.exe");
            foreach (var path in paths)
                if (pathExists(path)) return GetBashShellConfig(path, p, env);
            var gitBash = FindGitBashOfGitOnPath(p, pathExists, spawnSync);
            if (gitBash is not null) return GetBashShellConfig(gitBash, p, env);
            var bashOnPath = FindExecutableOnPath("bash.exe", p, pathExists, spawnSync);
            if (bashOnPath is not null) return GetBashShellConfig(bashOnPath, p, env);
            throw new InvalidOperationException(
                "No bash shell found. Options:\n" +
                "  1. Install Git for Windows: https://git-scm.com/download/win\n" +
                "  2. Add your bash to PATH (Cygwin, MSYS2, etc.)\n" +
                "  3. Set shellPath in settings.json\n\n" +
                "Searched Git Bash in:\n" +
                string.Join("\n", paths.Select(x => $"  {x}")) +
                (paths.Count > 0 ? "\n" : "") +
                "  the Git for Windows installation of git.exe on PATH");
        }
        if (pathExists("/bin/bash")) return GetBashShellConfig("/bin/bash", p, env);
        var bash = FindExecutableOnPath("bash", p, pathExists, spawnSync);
        if (bash is not null) return GetBashShellConfig(bash, p, env);
        return new ShellConfig { Shell = "sh", Args = ["-c"] };
    }

    public static ShellConfig GetPowerShellConfig(
        string? platform = null,
        IReadOnlyDictionary<string, string?>? env = null,
        Func<string, bool>? pathExists = null,
        Func<string, string[], SpawnSyncResult>? spawnSync = null)
    {
        var p = platform ?? PlatformPaths.HostPlatform;
        if (p != "win32") throw new InvalidOperationException("The powershell tool is only available on Windows.");
        pathExists ??= DefaultPathExists;
        spawnSync ??= (cmd, args) => DefaultSpawnSync(cmd, args);
        string? shell = FindExecutableOnPath("pwsh.exe", p, pathExists, spawnSync);
        var programFiles = Env(env, "ProgramFiles");
        if (shell is null && !string.IsNullOrEmpty(programFiles))
        {
            var pwsh7 = Win32Join(programFiles, "PowerShell", "7", "pwsh.exe");
            if (pathExists(pwsh7)) shell = pwsh7;
        }
        shell ??= FindExecutableOnPath("powershell.exe", p, pathExists, spawnSync);
        var systemRoot = Env(env, "SystemRoot");
        if (shell is null && !string.IsNullOrEmpty(systemRoot))
        {
            var windowsPowerShell = Win32Join(systemRoot, "System32", "WindowsPowerShell", "v1.0", "powershell.exe");
            if (pathExists(windowsPowerShell)) shell = windowsPowerShell;
        }
        if (shell is null)
            throw new InvalidOperationException("No PowerShell executable found. Install PowerShell or add powershell.exe/pwsh.exe to PATH.");
        return new ShellConfig { Shell = shell, Args = PowerShellArgs.ToList() };
    }

    public static string SanitizeBinaryOutput(string str) =>
        Regex.Replace(str, "[\x00-\x08\x0B\x0C\x0E-\x1F\uFFF9-\uFFFB]", "");

    public static string ResolvePowerShellTelemetryOptout(string? existing) =>
        string.IsNullOrEmpty(existing) ? "1" : existing;

    public static string BuildPowerShellCommand(string command, string shellPath)
    {
        var fileName = shellPath.Replace('/', '\\').Split('\\').Last().ToLowerInvariant();
        var suffix = fileName == "powershell.exe" && !command.EndsWith('`') ? WindowsPowerShellExitSuffix : "";
        return Utf8OutputPrefix + command + suffix;
    }
}
