using System.Text.RegularExpressions;

namespace PiSharp.Core.Platform;

public sealed record PathInputOptions(bool Trim = false, bool ExpandTilde = true, string? HomeDir = null);

public static class PlatformPaths
{
    public static string HostPlatform => OperatingSystem.IsWindows() ? "win32" : OperatingSystem.IsMacOS() ? "darwin" : "linux";

    public static string HomeDirectory =>
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile, Environment.SpecialFolderOption.DoNotVerify) is { Length: > 0 } h
            ? h
            : Environment.GetEnvironmentVariable("HOME") ?? "";

    private static string PlatformValue(string? platform) => platform ?? HostPlatform;

    public static string CanonicalizePath(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                var info = new FileInfo(path);
                var target = info.LinkTarget is not null ? info.ResolveLinkTarget(true) : null;
                return target?.FullName ?? Path.GetFullPath(path);
            }
            if (Directory.Exists(path))
            {
                var info = new DirectoryInfo(path);
                var target = info.LinkTarget is not null ? info.ResolveLinkTarget(true) : null;
                return target?.FullName ?? Path.GetFullPath(path);
            }
        }
        catch { }
        return path;
    }

    private static bool IsWinDriveAbsolute(string p) => Regex.IsMatch(p, @"^[A-Za-z]:[\\/]");
    private static bool IsWinUnc(string p) => p.StartsWith("\\\\", StringComparison.Ordinal);
    private static bool IsWinAbsolute(string p) => IsWinDriveAbsolute(p) || IsWinUnc(p);

    private static string NormalizeWinSeparators(string p) => p.Replace('/', '\\');

    private static string Win32Normalize(string path)
    {
        if (string.IsNullOrEmpty(path)) return ".";
        var p = NormalizeWinSeparators(path);
        string prefix = "";
        string rest;
        if (IsWinUnc(p))
        {
            // \\server\share\rest
            var parts = p[2..].Split('\\', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length >= 2)
            {
                prefix = $"\\\\{parts[0]}\\{parts[1]}";
                rest = string.Join('\\', parts.Skip(2));
            }
            else
            {
                prefix = "\\\\" + string.Join('\\', parts);
                rest = "";
            }
        }
        else if (Regex.IsMatch(p, @"^[A-Za-z]:"))
        {
            prefix = p[..2];
            rest = p.Length > 2 && p[2] == '\\' ? p[3..] : p[2..];
        }
        else
        {
            rest = p;
        }
        var segments = new List<string>();
        foreach (var part in rest.Split('\\'))
        {
            if (part.Length == 0 || part == ".") continue;
            if (part == "..")
            {
                if (segments.Count > 0 && segments[^1] != "..") segments.RemoveAt(segments.Count - 1);
                else if (prefix.Length == 0) segments.Add("..");
                continue;
            }
            segments.Add(part);
        }
        var body = string.Join('\\', segments);
        if (prefix.Length > 0) return body.Length > 0 ? $"{prefix}\\{body}" : (prefix.EndsWith('\\') ? prefix : prefix + "\\");
        return body.Length > 0 ? body : ".";
    }

    private static string Win32Resolve(string path, string? baseDir = null)
    {
        var p = NormalizeWinSeparators(path);
        if (IsWinAbsolute(p)) return Win32Normalize(p);
        var basePath = baseDir ?? Directory.GetCurrentDirectory();
        if (!IsWinAbsolute(NormalizeWinSeparators(basePath)))
        {
            // For simulated Windows on non-Windows hosts, resolve relative against a synthetic drive cwd.
            basePath = "C:\\";
        }
        if (p.StartsWith('\\') && !p.StartsWith("\\\\", StringComparison.Ordinal))
        {
            var b = Win32Normalize(basePath);
            var drive = Regex.Match(b, @"^[A-Za-z]:").Value;
            if (drive.Length == 0) drive = "C:";
            p = drive + p;
            return Win32Normalize(p);
        }
        return Win32Normalize(Win32Normalize(basePath).TrimEnd('\\') + "\\" + p);
    }

    private static string PosixResolve(string path, string? baseDir = null)
    {
        var combined = path.StartsWith('/') ? path : (baseDir ?? Directory.GetCurrentDirectory()).TrimEnd('/') + "/" + path;
        var absolute = combined.StartsWith('/');
        var segments = new List<string>();
        foreach (var part in combined.Split('/'))
        {
            if (part.Length == 0 || part == ".") continue;
            if (part == "..")
            {
                if (segments.Count > 0 && segments[^1] != "..") segments.RemoveAt(segments.Count - 1);
                else if (!absolute) segments.Add("..");
                continue;
            }
            segments.Add(part);
        }
        var body = string.Join('/', segments);
        if (absolute) return "/" + body;
        return body.Length > 0 ? body : ".";
    }

    public static string GetPathComparisonKey(string path, string? platform = null)
    {
        var p = PlatformValue(platform);
        var resolved = p == "win32" ? Win32Resolve(path) : PosixResolve(path);
        return p == "win32" ? resolved.ToLowerInvariant() : resolved;
    }

    public static bool PathsEqual(string left, string right, string? platform = null) =>
        GetPathComparisonKey(left, platform) == GetPathComparisonKey(right, platform);

    public static bool IsPathWithin(string parent, string child, string? platform = null)
    {
        var p = PlatformValue(platform);
        var parentKey = GetPathComparisonKey(parent, p);
        var childKey = GetPathComparisonKey(child, p);
        if (childKey == parentKey) return true;
        var sep = p == "win32" ? "\\" : "/";
        var prefix = parentKey.EndsWith(sep, StringComparison.Ordinal) ? parentKey : parentKey + sep;
        return childKey.StartsWith(prefix, StringComparison.Ordinal);
    }

    private static string Win32Relative(string from, string to)
    {
        var f = Win32Normalize(from);
        var t = Win32Normalize(to);
        // Same drive/UNC root check
        string fRoot, tRoot, fRest, tRest;
        if (IsWinUnc(f) && IsWinUnc(t))
        {
            var fp = f[2..].Split('\\');
            var tp = t[2..].Split('\\');
            if (fp.Length < 2 || tp.Length < 2 || !fp[0].Equals(tp[0], StringComparison.OrdinalIgnoreCase) || !fp[1].Equals(tp[1], StringComparison.OrdinalIgnoreCase)) return t;
            fRoot = $"\\\\{fp[0]}\\{fp[1]}";
            tRoot = $"\\\\{tp[0]}\\{tp[1]}";
            fRest = string.Join('\\', fp.Skip(2));
            tRest = string.Join('\\', tp.Skip(2));
        }
        else if (Regex.IsMatch(f, @"^[A-Za-z]:") && Regex.IsMatch(t, @"^[A-Za-z]:"))
        {
            if (!f[..2].Equals(t[..2], StringComparison.OrdinalIgnoreCase)) return t;
            fRoot = f[..2];
            tRoot = t[..2];
            fRest = f.Length > 2 ? f[3..] : "";
            tRest = t.Length > 2 ? t[3..] : "";
        }
        else return t;
        var fSegs = fRest.Split('\\', StringSplitOptions.RemoveEmptyEntries);
        var tSegs = tRest.Split('\\', StringSplitOptions.RemoveEmptyEntries);
        var common = 0;
        while (common < fSegs.Length && common < tSegs.Length && fSegs[common].Equals(tSegs[common], StringComparison.OrdinalIgnoreCase)) common++;
        var up = Enumerable.Repeat("..", fSegs.Length - common);
        var down = tSegs.Skip(common);
        var rel = string.Join('\\', up.Concat(down));
        return rel;
    }

    public static string ShortenHomePath(string path, string homeDir, string? platform = null)
    {
        var p = PlatformValue(platform);
        if (string.IsNullOrEmpty(homeDir)) return path;
        var isAbs = p == "win32" ? IsWinAbsolute(NormalizeWinSeparators(path)) : path.StartsWith('/');
        if (!isAbs || !IsPathWithin(homeDir, path, p)) return path;
        var relative = p == "win32" ? Win32Relative(homeDir, path) : PosixResolve(path).Substring(Math.Min(PosixResolve(path).Length, PosixResolve(homeDir).Length)).TrimStart('/');
        if (p != "win32")
        {
            var rp = PosixResolve(path);
            var rh = PosixResolve(homeDir);
            relative = rp == rh ? "" : rp.Length > rh.Length ? rp[(rh == "/" ? 1 : rh.Length + 1)..] : rp;
            if (rh == "/" && rp.Length > 1) relative = rp[1..];
        }
        var sep = p == "win32" ? "\\" : "/";
        return relative.Length > 0 ? $"~{sep}{relative}" : "~";
    }

    public static bool IsLocalPath(string value)
    {
        var trimmed = value.Trim();
        if (trimmed.StartsWith("npm:") || trimmed.StartsWith("git:") || trimmed.StartsWith("github:") ||
            trimmed.StartsWith("http:") || trimmed.StartsWith("https:") || trimmed.StartsWith("ssh:") ||
            trimmed.StartsWith("builtin:")) return false;
        return true;
    }

    public static string NormalizeWindowsShellPath(string filePath)
    {
        if (!filePath.StartsWith('/') || filePath.StartsWith("//", StringComparison.Ordinal) || filePath.Contains('\\')) return filePath;
        var match = Regex.Match(filePath, @"^/(?:mnt/|cygdrive/)?([a-z])(?:/(.*))?$", RegexOptions.IgnoreCase);
        if (!match.Success) return filePath;
        var suffix = match.Groups[2].Success ? match.Groups[2].Value.Replace('/', '\\') : "";
        return $"{match.Groups[1].Value.ToUpperInvariant()}:\\{suffix}";
    }

    public static string NormalizePath(string input, PathInputOptions? options = null, string? platform = null)
    {
        options ??= new PathInputOptions();
        var p = PlatformValue(platform);
        var normalized = options.Trim ? input.Trim() : input;
        if (p == "win32") normalized = NormalizeWindowsShellPath(normalized);
        if (options.ExpandTilde)
        {
            var home = options.HomeDir ?? HomeDirectory;
            if (normalized == "~") return home;
            if (normalized.StartsWith("~/", StringComparison.Ordinal) || (p == "win32" && normalized.StartsWith("~\\", StringComparison.Ordinal)))
                return p == "win32" ? home.TrimEnd('\\') + "\\" + normalized[2..] : home.TrimEnd('/') + "/" + normalized[2..];
        }
        if (normalized.StartsWith("file://", StringComparison.Ordinal))
        {
            if (!Uri.TryCreate(normalized, UriKind.Absolute, out var uri) || uri.Scheme != "file")
                throw new InvalidOperationException($"Invalid file URL: {normalized}");
            var local = Uri.UnescapeDataString(uri.AbsolutePath);
            if (p == "win32" && Regex.IsMatch(local, @"^/[A-Za-z]:/"))
                local = local[1..].Replace('/', '\\');
            return local;
        }
        return normalized;
    }

    public static string ResolvePath(string input, string? baseDir = null, PathInputOptions? options = null, string? platform = null)
    {
        var p = PlatformValue(platform);
        var normalized = NormalizePath(input, options, p);
        var normalizedBase = NormalizePath(baseDir ?? Directory.GetCurrentDirectory(), new PathInputOptions(ExpandTilde: options?.ExpandTilde ?? true, HomeDir: options?.HomeDir), p);
        if (p == "win32")
        {
            var resolved = IsWinAbsolute(NormalizeWinSeparators(normalized))
                ? Win32Resolve(normalized)
                : Win32Resolve(normalized, normalizedBase);
            return resolved.Length > 3 && resolved.EndsWith('\\') ? resolved.TrimEnd('\\') : resolved;
        }
        return PosixResolve(normalized, normalizedBase);
    }

    public static string? GetCwdRelativePath(string filePath, string cwd, string? platform = null)
    {
        var p = PlatformValue(platform);
        var resolvedCwd = ResolvePath(cwd, null, null, p);
        var resolvedPath = ResolvePath(filePath, resolvedCwd, null, p);
        string relative;
        if (p == "win32")
        {
            if (!PathsEqual(resolvedCwd, resolvedPath, p) && !IsPathWithin(resolvedCwd, resolvedPath, p)) return null;
            relative = Win32Relative(resolvedCwd, resolvedPath);
        }
        else
        {
            if (!PathsEqual(resolvedCwd, resolvedPath, p) && !IsPathWithin(resolvedCwd, resolvedPath, p)) return null;
            relative = resolvedPath == resolvedCwd ? "" : resolvedCwd == "/" ? resolvedPath[1..] : resolvedPath[(resolvedCwd.Length + 1)..];
        }
        return relative.Length > 0 ? relative : ".";
    }

    public static string FormatPathRelativeToCwdOrAbsolute(string filePath, string cwd, string? platform = null)
    {
        var p = PlatformValue(platform);
        var absolutePath = ResolvePath(filePath, cwd, null, p);
        var rel = GetCwdRelativePath(absolutePath, cwd, p) ?? absolutePath;
        var sep = p == "win32" ? '\\' : '/';
        return rel.Replace(sep, '/');
    }

    public static string? ResolveLinkUrl(string href, string cwd, string? platform = null)
    {
        if (Regex.IsMatch(href, @"^(https?|mailto|file):", RegexOptions.IgnoreCase)) return href;
        var filePath = Regex.Replace(href, @"(:\d+(:\d+)?|#L\d+(-L?\d+)?)$", "");
        if (string.IsNullOrEmpty(filePath)) return null;
        var absolutePath = ResolvePath(filePath, cwd, null, platform);
        if (!File.Exists(absolutePath) && !Directory.Exists(absolutePath)) return null;
        return new Uri(Path.GetFullPath(absolutePath)).AbsoluteUri;
    }
}
