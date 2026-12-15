using System.Runtime.InteropServices;

namespace PiSharp.Core.Paths;

/// <summary>Path normalization and resolution matching Pi's utils/paths.ts contract on the current platform.</summary>
public static class PiPaths
{
    public static string HomeDirectory =>
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile, Environment.SpecialFolderOption.DoNotVerify) is { Length: > 0 } h
            ? h
            : Environment.GetEnvironmentVariable("HOME") ?? "";

    public static bool IsWindows => OperatingSystem.IsWindows();

    public static string NormalizePath(string input, bool trim = false, bool expandTilde = true, string? homeDir = null)
    {
        var normalized = trim ? input.Trim() : input;
        if (IsWindows) normalized = NormalizeWindowsShellPath(normalized);

        if (expandTilde)
        {
            var home = homeDir ?? HomeDirectory;
            if (normalized == "~") return home;
            if (normalized.StartsWith("~/", StringComparison.Ordinal) || (IsWindows && normalized.StartsWith("~\\", StringComparison.Ordinal)))
                return Path.Combine(home, normalized[2..]);
        }

        if (normalized.StartsWith("file://", StringComparison.Ordinal))
        {
            try
            {
                var uri = new Uri(normalized);
                if (!string.IsNullOrEmpty(uri.Host) && !string.Equals(uri.Host, "localhost", StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException($"File URL host must be \"localhost\" or empty on {PlatformName}");
                return Uri.UnescapeDataString(uri.AbsolutePath);
            }
            catch (InvalidOperationException) { throw; }
            catch
            {
                // Malformed file URL stays as given, like fileURLToPath failures surfaced by callers.
                return normalized;
            }
        }

        return normalized;
    }

    public static string NormalizeWindowsShellPath(string filePath)
    {
        if (!filePath.StartsWith('/') || filePath.StartsWith("//", StringComparison.Ordinal) || filePath.Contains('\\')) return filePath;
        var match = System.Text.RegularExpressions.Regex.Match(filePath, @"^/(?:mnt/|cygdrive/)?([a-z])(?:/(.*))?$", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        if (!match.Success) return filePath;
        var suffix = match.Groups[2].Success ? match.Groups[2].Value.Replace('/', '\\') : "";
        return $"{match.Groups[1].Value.ToUpperInvariant()}:\\{suffix}";
    }

    public static string ResolvePath(string input, string? baseDir = null, bool expandTilde = true, string? homeDir = null, bool trim = false)
    {
        var normalized = NormalizePath(input, trim: trim, expandTilde: expandTilde, homeDir: homeDir);
        var normalizedBase = NormalizePath(baseDir ?? Directory.GetCurrentDirectory(), expandTilde: expandTilde, homeDir: homeDir);
        if (Path.IsPathRooted(normalized)) return CleanFullPath(normalized);
        return CleanFullPath(Path.Combine(normalizedBase, normalized));
    }

    private static string CleanFullPath(string path)
    {
        var full = Path.GetFullPath(path);
        // Node's path.resolve keeps no trailing slash except for the root.
        if (full.Length > 1 && (full.EndsWith(Path.DirectorySeparatorChar) || full.EndsWith(Path.AltDirectorySeparatorChar)))
        {
            var root = Path.GetPathRoot(full);
            if (full != root) full = full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }
        return full;
    }

    public static bool IsLocalPath(string value)
    {
        var trimmed = value.Trim();
        return !(trimmed.StartsWith("npm:", StringComparison.Ordinal) ||
                 trimmed.StartsWith("git:", StringComparison.Ordinal) ||
                 trimmed.StartsWith("github:", StringComparison.Ordinal) ||
                 trimmed.StartsWith("http:", StringComparison.Ordinal) ||
                 trimmed.StartsWith("https:", StringComparison.Ordinal) ||
                 trimmed.StartsWith("ssh:", StringComparison.Ordinal) ||
                 trimmed.StartsWith("builtin:", StringComparison.Ordinal));
    }

    public static string CanonicalizePath(string path)
    {
        try
        {
            FileSystemInfo info = Directory.Exists(path) ? new DirectoryInfo(path) : new FileInfo(path);
            return info.ResolveLinkTarget(true)?.FullName ?? Path.GetFullPath(path);
        }
        catch
        {
            return path;
        }
    }

    public static string ComparisonKey(string path)
    {
        var resolved = CleanFullPath(Path.IsPathRooted(path) ? path : Path.Combine(Directory.GetCurrentDirectory(), path));
        return IsWindows ? resolved.ToLowerInvariant() : resolved;
    }

    public static bool PathsEqual(string left, string right) => ComparisonKey(left) == ComparisonKey(right);

    public static bool IsPathWithin(string parent, string child)
    {
        var parentKey = ComparisonKey(parent);
        var childKey = ComparisonKey(child);
        if (parentKey == childKey) return true;
        var sep = Path.DirectorySeparatorChar;
        var prefix = parentKey.EndsWith(sep) ? parentKey : parentKey + sep;
        return childKey.StartsWith(prefix, IsWindows ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
    }

    public static string GetDefaultAgentDir() => Path.Combine(HomeDirectory, ".pi", "agent");

    public static string GetAgentDir()
    {
        var env = Environment.GetEnvironmentVariable("PI_CODING_AGENT_DIR");
        return string.IsNullOrEmpty(env) ? GetDefaultAgentDir() : NormalizePath(env);
    }

    public static string GetPackageDir()
    {
        var env = Environment.GetEnvironmentVariable("PI_PACKAGE_DIR");
        if (!string.IsNullOrEmpty(env)) return NormalizePath(env);
        return AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar);
    }

    public static string GetDefaultSessionDir(string cwd, string agentDir)
    {
        var resolvedCwd = ResolvePath(cwd);
        var resolvedAgentDir = ResolvePath(agentDir);
        var safe = "--" + System.Text.RegularExpressions.Regex.Replace(resolvedCwd.TrimStart('/', '\\'), @"[/\\:]", "-") + "--";
        return Path.Combine(resolvedAgentDir, "sessions", safe);
    }

    public static string GetSessionsDir(string agentDir) => Path.Combine(agentDir, "sessions");

    public static string PlatformName => OperatingSystem.IsWindows() ? "win32" : OperatingSystem.IsMacOS() ? "darwin" : OperatingSystem.IsLinux() ? "linux" : "unknown";

    public static string ArchName => RuntimeInformation.ProcessArchitecture switch
    {
        Architecture.X64 => "x64",
        Architecture.Arm64 => "arm64",
        Architecture.X86 => "ia32",
        Architecture.Arm => "arm",
        _ => RuntimeInformation.ProcessArchitecture.ToString().ToLowerInvariant(),
    };
}
