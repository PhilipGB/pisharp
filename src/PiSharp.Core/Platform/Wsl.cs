using System.Text.RegularExpressions;

namespace PiSharp.Core.Platform;

public static class PlatformWsl
{
    public static bool IsWSL(string? platform = null, IReadOnlyDictionary<string, string?>? env = null, Func<string?>? readProcVersion = null)
    {
        var p = platform ?? PlatformPaths.HostPlatform;
        if (p != "linux") return false;
        string? Get(string key) => env is not null ? (env.TryGetValue(key, out var v) ? v : null) : Environment.GetEnvironmentVariable(key);
        if (!string.IsNullOrEmpty(Get("WSL_DISTRO_NAME")) || !string.IsNullOrEmpty(Get("WSL_INTEROP")) || !string.IsNullOrEmpty(Get("WSLENV")))
            return true;
        try
        {
            var release = readProcVersion is not null ? readProcVersion() : (File.Exists("/proc/version") ? File.ReadAllText("/proc/version") : null);
            return release is not null && Regex.IsMatch(release, "microsoft|wsl", RegexOptions.IgnoreCase);
        }
        catch { return false; }
    }
}
