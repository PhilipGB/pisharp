using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;
using PiSharp.Core.Paths;

namespace PiSharp.Core.Config;

/// <summary>Resolves $NAME / ${NAME} / !command configuration values with Pi's escaping and caching rules.</summary>
public static class ConfigValue
{
    private static readonly Dictionary<string, string?> CommandCache = new();
    private static readonly Regex EnvNameRe = new(@"^[A-Za-z_][A-Za-z0-9_]*$", RegexOptions.Compiled);
    private static readonly Regex EnvPrefixRe = new(@"^[A-Za-z_][A-Za-z0-9_]*", RegexOptions.Compiled);

    private abstract record Part;
    private sealed record Literal(string Value) : Part;
    private sealed record Env(string Name) : Part;

    private sealed record Reference(bool IsCommand, string Config, List<Part>? Parts);

    private static Reference Parse(string config)
    {
        if (config.StartsWith('!')) return new Reference(true, config, null);
        var parts = new List<Part>();
        var index = 0;
        void AppendLiteral(string value)
        {
            if (value.Length == 0) return;
            if (parts.Count > 0 && parts[^1] is Literal l) parts[^1] = new Literal(l.Value + value);
            else parts.Add(new Literal(value));
        }

        while (index < config.Length)
        {
            var dollar = config.IndexOf('$', index);
            if (dollar < 0)
            {
                AppendLiteral(config[index..]);
                break;
            }
            AppendLiteral(config[index..dollar]);
            var next = dollar + 1 < config.Length ? config[dollar + 1] : '\0';
            if (next == '$' || next == '!')
            {
                AppendLiteral(next.ToString());
                index = dollar + 2;
                continue;
            }
            if (next == '{')
            {
                var end = config.IndexOf('}', dollar + 2);
                if (end < 0)
                {
                    AppendLiteral("$");
                    index = dollar + 1;
                    continue;
                }
                var name = config[(dollar + 2)..end];
                if (EnvNameRe.IsMatch(name)) parts.Add(new Env(name));
                else AppendLiteral(config[dollar..(end + 1)]);
                index = end + 1;
                continue;
            }
            var match = EnvPrefixRe.Match(config[(dollar + 1)..]);
            if (match.Success)
            {
                parts.Add(new Env(match.Value));
                index = dollar + 1 + match.Length;
                continue;
            }
            AppendLiteral("$");
            index = dollar + 1;
        }
        return new Reference(false, config, parts);
    }

    private static string? EnvValue(string name, IReadOnlyDictionary<string, string>? env)
    {
        if (env is not null && env.TryGetValue(name, out var value) && !string.IsNullOrEmpty(value)) return value;
        var process = Environment.GetEnvironmentVariable(name);
        return string.IsNullOrEmpty(process) ? null : process;
    }

    public static string? Resolve(string config, IReadOnlyDictionary<string, string>? env = null)
    {
        var reference = Parse(config);
        if (reference.IsCommand) return ExecuteCommand(reference.Config);
        var sb = new StringBuilder();
        foreach (var part in reference.Parts!)
        {
            if (part is Literal l) sb.Append(l.Value);
            else if (part is Env e)
            {
                var v = EnvValue(e.Name, env);
                if (v is null) return null;
                sb.Append(v);
            }
        }
        return sb.ToString();
    }

    public static string ResolveOrThrow(string config, string description, IReadOnlyDictionary<string, string>? env = null)
    {
        var reference = Parse(config);
        string? value;
        if (reference.IsCommand)
        {
            value = ExecuteCommandUncached(reference.Config);
            if (value is not null) return value;
            throw new InvalidOperationException($"Failed to resolve {description} from shell command: {reference.Config[1..]}");
        }
        var sb = new StringBuilder();
        var missing = new List<string>();
        foreach (var part in reference.Parts!)
        {
            if (part is Literal l) sb.Append(l.Value);
            else if (part is Env e)
            {
                var v = EnvValue(e.Name, env);
                if (v is null)
                {
                    if (!missing.Contains(e.Name)) missing.Add(e.Name);
                }
                else sb.Append(v);
            }
        }
        if (missing.Count == 0) return sb.ToString();
        if (missing.Count == 1) throw new InvalidOperationException($"Failed to resolve {description} from environment variable: {missing[0]}");
        throw new InvalidOperationException($"Failed to resolve {description} from environment variables: {string.Join(", ", missing)}");
    }

    public static bool IsCommand(string config) => config.StartsWith('!');

    public static bool IsConfigured(string config, IReadOnlyDictionary<string, string>? env = null)
    {
        var reference = Parse(config);
        if (reference.IsCommand) return true;
        return reference.Parts!.OfType<Env>().All(e => EnvValue(e.Name, env) is not null);
    }

    public static Dictionary<string, string>? ResolveHeaders(JsonObjectLike? headers, IReadOnlyDictionary<string, string>? env = null)
    {
        if (headers is null) return null;
        var result = new Dictionary<string, string>();
        foreach (var (key, value) in headers.Values)
        {
            var resolved = Resolve(value, env);
            if (!string.IsNullOrEmpty(resolved)) result[key] = resolved;
        }
        return result.Count > 0 ? result : null;
    }

    public static Dictionary<string, string>? ResolveHeadersOrThrow(IReadOnlyDictionary<string, string>? headers, string description, IReadOnlyDictionary<string, string>? env = null)
    {
        if (headers is null) return null;
        var result = new Dictionary<string, string>();
        foreach (var (key, value) in headers) result[key] = ResolveOrThrow(value, $"{description} header \"{key}\"", env);
        return result;
    }

    private static string? ExecuteCommand(string commandConfig)
    {
        if (CommandCache.TryGetValue(commandConfig, out var cached)) return cached;
        var result = ExecuteCommandUncached(commandConfig);
        CommandCache[commandConfig] = result;
        return result;
    }

    private static string? ExecuteCommandUncached(string commandConfig)
    {
        var command = commandConfig[1..];
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = OperatingSystem.IsWindows() ? "cmd.exe" : "/bin/sh",
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                RedirectStandardInput = true,
                UseShellExecute = false,
            };
            if (OperatingSystem.IsWindows())
            {
                psi.ArgumentList.Add("/c");
                psi.ArgumentList.Add(command);
            }
            else
            {
                psi.ArgumentList.Add("-c");
                psi.ArgumentList.Add(command);
            }
            using var proc = Process.Start(psi);
            if (proc is null) return null;
            var stdoutTask = proc.StandardOutput.ReadToEndAsync();
            if (!proc.WaitForExit(10000))
            {
                try { proc.Kill(entireProcessTree: true); } catch { }
                return null;
            }
            var stdout = stdoutTask.GetAwaiter().GetResult().Trim();
            return proc.ExitCode == 0 && stdout.Length > 0 ? stdout : null;
        }
        catch
        {
            return null;
        }
    }

    public static void ClearCache() => CommandCache.Clear();
}

/// <summary>Minimal ordered string map used by config headers before resolution.</summary>
public sealed class JsonObjectLike
{
    public List<(string Key, string Value)> Values { get; } = new();
}
