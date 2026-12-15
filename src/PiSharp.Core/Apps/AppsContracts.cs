using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using PiSharp.Core.Env;
using PiSharp.Core.Json;

namespace PiSharp.Core.Apps;

public static class P4Paths
{
    private static readonly Regex WindowsRoot = new(@"^(?:[A-Za-z]:[\\/]|\\\\[^\\/]+[\\/][^\\/]+(?:[\\/]|$))");
    public static readonly string FullPathPattern = @"^(?:/|(?:[A-Za-z]:[\\/]|\\\\[^\\/]+[\\/][^\\/]+(?:[\\/]|$)))";
    public const string PosixPlaced = @"^(?:/|(?:/(?!\.\.?(?:/|$))[^/\x00]+)+)$";
    public const string WindowsPlaced = @"^(?:[A-Za-z]:|\\\\(?!(?:\.\.?|\?)\\)[^\\/\\x00]+\\\\(?!\.\.?\\)[^\\/\\x00]+)\\(?:(?!\.\.?(?:\\|$))[^\\/\\x00]+(?:\\(?!\.\.?(?:\\|$))[^\\/\\x00]+)*)?$";
    public static readonly string PlacedPathPattern = $"{PosixPlaced}|{WindowsPlaced}";

    private sealed record Rules(bool Windows)
    {
        public string System => Windows ? "windows" : "posix";
        public string Separator => Windows ? "\\" : "/";
        public int RootLength(string path) => Windows ? (WindowsRoot.Match(path) is { Success: true } m ? m.Length : 0) : (path.StartsWith('/') ? 1 : 0);
        public bool Separates(char c) => Windows ? c is '\\' or '/' : c == '/';
    }
    private static readonly Rules PosixRules = new(false);
    private static readonly Rules WindowsRules = new(true);
    public sealed record PathParts(bool Windows, string Root, string[] Names);

    private static Rules? RulesOf(string path)
    {
        if (PosixRules.RootLength(path) > 0) return PosixRules;
        return WindowsRules.RootLength(path) > 0 ? WindowsRules : null;
    }

    public static bool IsFullPath(string path) => RulesOf(path) is not null;

    private static string[] Split(string text, Rules rules) => rules.Windows ? Regex.Split(text, @"[\\/]") : text.Split('/');

    private static string RootOf(string spelled, Rules rules)
    {
        if (!rules.Windows) return "/";
        var bare = spelled.Length > 0 && rules.Separates(spelled[^1]) ? spelled[..^1] : spelled;
        return bare.Replace("/", "\\") + "\\";
    }

    public static PathParts? PathPartsOf(string path, string relative = "")
    {
        var full = IsFullPath(relative);
        var basePath = full ? relative : path;
        var rules = RulesOf(basePath);
        if (rules is null) return null;
        var length = rules.RootLength(basePath);
        var names = new List<string>();
        var parts = full ? new[] { basePath[length..] } : new[] { basePath[length..], relative };
        foreach (var part in parts)
            foreach (var name in Split(part, rules))
            {
                if (name.Length == 0 || name == ".") continue;
                if (name == "..") { if (names.Count > 0) names.RemoveAt(names.Count - 1); }
                else names.Add(name);
            }
        return new PathParts(rules.Windows, RootOf(basePath[..length], rules), names.ToArray());
    }

    private static string PathOf(Rules rules, string root, IEnumerable<string> names) => root + string.Join(rules.Separator, names);

    public static string? ResolvedPath(string folder, string relative)
    {
        var parts = PathPartsOf(folder, relative);
        return parts is null ? null : PathOf(parts.Windows ? WindowsRules : PosixRules, parts.Root, parts.Names);
    }
    public static string? NormalPath(string path)
    {
        var parts = PathPartsOf(path);
        return parts is null ? null : PathOf(parts.Windows ? WindowsRules : PosixRules, parts.Root, parts.Names);
    }
    public static string? AppendedPath(string folder, string relative)
    {
        var parts = PathPartsOf(folder);
        if (parts is null) return null;
        var rules = parts.Windows ? WindowsRules : PosixRules;
        var names = parts.Names.ToList();
        foreach (var name in Split(relative, rules))
        {
            if (name.Length == 0 || name == ".") continue;
            if (name == "..") { if (names.Count > 0) names.RemoveAt(names.Count - 1); }
            else names.Add(name);
        }
        return PathOf(rules, parts.Root, names);
    }
    public static int LastSeparator(string text, string folder)
    {
        var rules = RulesOf(text) ?? RulesOf(folder) ?? PosixRules;
        var root = rules.RootLength(text);
        for (var at = text.Length - 1; at >= root; at--) if (rules.Separates(text[at])) return at;
        return root - 1;
    }
    public static string? ParentPath(string path)
    {
        var parts = PathPartsOf(path);
        return parts is null ? null : PathOf(parts.Windows ? WindowsRules : PosixRules, parts.Root, parts.Names.Take(Math.Max(0, parts.Names.Length - 1)));
    }
    public static string LastName(string path)
    {
        var rules = RulesOf(path) ?? WindowsRules;
        var rest = path[rules.RootLength(path)..];
        var names = Split(rest, rules).Where(n => n.Length > 0).ToList();
        return names.Count > 0 ? names[^1] : "";
    }
    public static string[]? PathBelow(string folder, string path)
    {
        var outer = PathPartsOf(folder);
        var inner = PathPartsOf(path);
        if (outer is null || inner is null || outer.Windows != inner.Windows) return null;
        if (outer.Root != inner.Root || inner.Names.Length < outer.Names.Length) return null;
        for (var i = 0; i < outer.Names.Length; i++) if (outer.Names[i] != inner.Names[i]) return null;
        return inner.Names[outer.Names.Length..];
    }
    public static string? FromHome(string path, string home)
    {
        var parts = PathPartsOf(home);
        if (parts is null || parts.Names.Length == 0) return null;
        var below = PathBelow(home, path);
        if (below is null) return null;
        var rules = parts.Windows ? WindowsRules : PosixRules;
        return below.Length == 0 ? "~" : "~" + rules.Separator + string.Join(rules.Separator, below);
    }
    private static string SegmentOf(string name) => name.Replace("%", "%25").Replace("\\", "%5C");
    private static string? NameOf(string segment)
    {
        var malformed = false;
        var name = Regex.Replace(segment, "%(?:25|5C)|%", m =>
        {
            if (m.Value == "%25") return "%";
            if (m.Value == "%5C") return "\\";
            malformed = true;
            return m.Value;
        });
        return malformed ? null : name;
    }
    public static string[] PathSegments(string path)
    {
        var parts = PathPartsOf(path);
        if (parts is null) return Array.Empty<string>();
        var raw = parts.Windows ? new[] { parts.Root[..^1] }.Concat(parts.Names).ToArray() : parts.Names;
        return raw.Select(SegmentOf).ToArray();
    }
    private static readonly Regex WindowsRootSegment = new(@"^(?:[A-Za-z]:|\\\\(?!(?:\.\.?|\?)\\)[^\\/]+\\(?!\.\.?$)[^\\/]+)$");
    public static string? SegmentsPath(IEnumerable<string> segments)
    {
        var unescaped = new List<string>();
        foreach (var seg in segments)
        {
            var name = NameOf(seg);
            if (name is null) return null;
            unescaped.Add(name);
        }
        var first = unescaped.FirstOrDefault();
        var windows = first is not null && WindowsRootSegment.IsMatch(first);
        var rules = windows ? WindowsRules : PosixRules;
        var names = windows ? unescaped.Skip(1).ToList() : unescaped;
        if (names.Any(n => n.Length == 0 || n == "." || n == ".." || n.Any(rules.Separates))) return null;
        return PathOf(rules, windows ? first + "\\" : "/", names);
    }
    public static string FileUrlPath(string url)
    {
        var uri = new Uri(url);
        var path = Uri.UnescapeDataString(uri.AbsolutePath);
        return Regex.IsMatch(path, @"^/[A-Za-z]:/") ? path[1..] : path;
    }
}

public static class AppPaths
{
    private static string PosixJoin(params string[] parts) => EnvPathsLogic.PiFoldersOn("linux", new Dictionary<string, string?>(), "/").Config is not null
        ? string.Join("/", JoinParts(parts))
        : "";
    private static IEnumerable<string> JoinParts(IEnumerable<string> parts)
    {
        var result = new List<string>();
        foreach (var raw in parts)
        {
            if (string.IsNullOrEmpty(raw)) continue;
            if (result.Count == 0) result.Add(raw);
            else if (result[^1].EndsWith('/')) result[^1] += raw.TrimStart('/');
            else if (raw.StartsWith('/')) result.Add(raw);
            else result[^1] += "/" + raw;
        }
        return result;
    }
    public static string Join(params string[] parts) => string.Join("/", JoinParts(parts));

    public static readonly (string Config, string Data, string State, string Cache) XdgVariables = ("XDG_CONFIG_HOME", "XDG_DATA_HOME", "XDG_STATE_HOME", "XDG_CACHE_HOME");
    public const string DefaultPi = "default";
    public const int DefaultPort = 8799;
    private static readonly Regex PiName = new(@"^[a-z0-9][a-z0-9_-]{0,31}$");
    public static bool IsPiName(string? name) => name is not null && PiName.IsMatch(name);

    public static (string Config, string Data, string State, string Cache) InOneDirectory(string dir) => (dir, dir, dir, Join(dir, "cache"));
    public static string ServerLog(string stateDir) => Join(stateDir, "logs", "server.log");

    public static (string Config, string Data, string State, string Cache) PiDirsOn(string platform, IReadOnlyDictionary<string, string?> env, string home, string name)
    {
        var folders = EnvPathsLogic.PiFoldersOn(platform, env, home);
        var titled = platform is "darwin" or "win32";
        // Matches pisDirsOn: config uses lowercase for non-win, data/state/cache use titled on darwin/win and lowercase on win config uses "Pis".
        if (platform == "win32")
        {
            var configFolderW = WinJoin(folders.Config, "Pis");
            var dataFolderW = WinJoin(folders.Data, titled ? "Pis" : "pis");
            var stateFolderW = WinJoin(folders.State, titled ? "Pis" : "pis");
            var cacheFolderW = WinJoin(folders.Cache, titled ? "Pis" : "pis");
            return (WinJoin(configFolderW, name), WinJoin(dataFolderW, name), WinJoin(stateFolderW, name), WinJoin(cacheFolderW, name));
        }
        var configFolder = Join(folders.Config, "pis");
        var dataFolder = Join(folders.Data, titled ? "Pis" : "pis");
        var stateFolder = Join(folders.State, titled ? "Pis" : "pis");
        var cacheFolder = Join(folders.Cache, titled ? "Pis" : "pis");
        return (Join(configFolder, name), Join(dataFolder, name), Join(stateFolder, name), Join(cacheFolder, name));
    }

    private static string WinJoin(string a, string b) => a.TrimEnd('\\') + "\\" + b.TrimStart('\\');

    public static (string Config, string Data, string State, string Cache) PisDirsOn(string platform, IReadOnlyDictionary<string, string?> env, string home)
    {
        var folders = EnvPathsLogic.PiFoldersOn(platform, env, home);
        var titled = platform is "darwin" or "win32" ? "Pis" : "pis";
        if (platform == "win32")
            return (WinJoin(folders.Config, "Pis"), WinJoin(folders.Data, titled), WinJoin(folders.State, titled), WinJoin(folders.Cache, titled));
        return (Join(folders.Config, "pis"), Join(folders.Data, titled), Join(folders.State, titled), Join(folders.Cache, titled));
    }
}

public static class P4Pipe
{
    public static string PipeOf(string path)
    {
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(path.ToLowerInvariant()))).ToLowerInvariant()[..32];
        return $"\\\\.\\pipe\\p4-{hash}";
    }
    public static bool IsNonce(string line) => Regex.IsMatch(line, "^[0-9a-f]{32}$");
    public static string ProofOf(string key, string nonce)
    {
        using var hmac = new HMACSHA256(Encoding.UTF8.GetBytes(key));
        var bytes = Encoding.UTF8.GetBytes("p4-channel-v1\0" + nonce);
        return Convert.ToHexString(hmac.ComputeHash(bytes)).ToLowerInvariant();
    }
    public static bool IsProof(string line, string key, string nonce)
    {
        var said = Encoding.UTF8.GetBytes(line);
        var expected = Encoding.UTF8.GetBytes(ProofOf(key, nonce));
        return CryptographicOperations.FixedTimeEquals(said, expected);
    }
}

public static class P2Apps
{
    private static readonly Regex SessionId = new(@"^[A-Za-z0-9][A-Za-z0-9_-]{0,127}$");
    public static string ServerDirectory(string dataDir) => AppPaths.Join(dataDir, "server");
    public static string UserPluginsDirectory(string dataDir) => AppPaths.Join(dataDir, "plugins");
    public static string SessionDirectory(string dataDir, string id)
    {
        if (!SessionId.IsMatch(id)) throw new InvalidOperationException($"Invalid session id {PiJson.Stringify(JsonValue.Create(id))}");
        return AppPaths.Join(dataDir, "sessions", id);
    }
    public static string HostStore(string dir) => AppPaths.Join(dir, "store.sqlite");
    public static string HostFiles(string dir) => AppPaths.Join(dir, "files");
    public static string TelemetryStore(string dataDir) => AppPaths.Join(dataDir, "telemetry.sqlite");
    public static string StripBom(string text) => text.StartsWith('\ufeff') ? text[1..] : text;
    public static string StripJsonComments(string input)
    {
        var first = Regex.Replace(input, "\"(?:\\\\.|[^\"\\\\])*\"|//[^\\n]*", m => m.Value.StartsWith('"') ? m.Value : "");
        return Regex.Replace(first, "\"(?:\\\\.|[^\"\\\\])*\"|,(\\s*[}\\]])", m => m.Groups[1].Success ? m.Groups[1].Value : m.Value);
    }
    public const int MaxServerNameLength = 63;
    public static string? NormalizeServerName(string name)
    {
        var line = Regex.Replace(name, @"\p{Cc}|\p{Cf}", " ");
        line = Regex.Replace(line, @"\s+", " ").Trim();
        var runes = line.EnumerateRunes().Take(MaxServerNameLength);
        var clipped = string.Concat(runes.Select(r => r.ToString())).Trim();
        return clipped.Length == 0 ? null : clipped;
    }

    public static bool IsRooted(string path) =>
        path == "~" || path.StartsWith("~/") || path.StartsWith('/') ||
        Regex.IsMatch(path, @"^[A-Za-z]:[\\/]") || path.StartsWith("\\\\");

    public static string JoinPath(string basePath, string path)
    {
        var windows = Regex.IsMatch(basePath, @"^[A-Za-z]:[\\/]") || basePath.Contains('\\');
        var separator = windows ? "\\" : "/";
        var root = windows ? (Regex.Match(basePath, @"^[A-Za-z]:").Value ?? "") + separator : "/";
        var parts = basePath[(windows ? root.Length : 0)..].Split(new[] { '\\', '/' }, StringSplitOptions.RemoveEmptyEntries).ToList();
        foreach (var part in path.Split(new[] { '\\', '/' }))
        {
            if (part.Length == 0 || part == ".") continue;
            if (part == "..") { if (parts.Count > 0) parts.RemoveAt(parts.Count - 1); }
            else parts.Add(part);
        }
        return root + string.Join(separator, parts);
    }

    public static string? LocationText(JsonObject location)
    {
        var env = PiJson.Str(location, "env");
        var cwd = PiJson.Str(location, "cwd") ?? "";
        return !string.IsNullOrEmpty(env) ? $"{env}:{cwd}" : cwd;
    }
    public static bool SameLocation(JsonObject a, JsonObject b) => PiJson.Str(a, "env") == PiJson.Str(b, "env") && PiJson.Str(a, "cwd") == PiJson.Str(b, "cwd");
    public static string ShortPath(string path) => Regex.Replace(path, @"^/(?:Users/[^/]+|home/[^/]+|root|data/data/com\.termux/files/home)(?=/|$)", "~");

    private static readonly Regex EnvPrefix = new(@"^([a-z0-9][a-z0-9_-]{0,31}):(.*)$", RegexOptions.Singleline);
    public static JsonObject ParseLocation(string text, IReadOnlyList<string> envs, string? fallbackEnv, string? fallbackCwd)
    {
        var input = text.Trim();
        var match = EnvPrefix.Match(input);
        var env = fallbackEnv;
        var path = input;
        if (match.Success && (envs.Contains(match.Groups[1].Value) || match.Groups[1].Value == "local" || match.Groups[1].Value.Length > 1))
        {
            var name = match.Groups[1].Value;
            if (envs.Contains(name)) env = name;
            else if (name == "local") env = null;
            else return new JsonObject { ["kind"] = "invalid", ["error"] = $"Unknown environment \"{name}\" (/envs lists them)" };
            path = match.Groups[2].Value.Trim();
        }
        if (path.Length == 0) path = env == fallbackEnv && !string.IsNullOrEmpty(fallbackCwd) ? fallbackCwd! : "~";
        else if (!IsRooted(path)) path = env == fallbackEnv && !string.IsNullOrEmpty(fallbackCwd) ? JoinPath(fallbackCwd!, path) : $"~/{path}";
        var result = new JsonObject { ["kind"] = "parsed" };
        var loc = new JsonObject { ["env"] = env is null ? null : JsonValue.Create(env) };
        loc["path"] = path;
        result["location"] = loc;
        return result;
    }

    public static JsonObject? EnvDefaultModel(IReadOnlyDictionary<string, string?> env)
    {
        var provider = env.TryGetValue("P2_PROVIDER", out var p) && !string.IsNullOrEmpty(p) ? p : env.TryGetValue("PI_MOBILE_PROVIDER", out var mp) && !string.IsNullOrEmpty(mp) ? mp : null;
        var modelId = env.TryGetValue("P2_MODEL", out var m) && !string.IsNullOrEmpty(m) ? m : env.TryGetValue("PI_MOBILE_MODEL", out var mm) && !string.IsNullOrEmpty(mm) ? mm : null;
        if ((provider is not null) != (modelId is not null)) throw new InvalidOperationException("Set both P2_PROVIDER and P2_MODEL");
        return provider is null || modelId is null ? null : new JsonObject { ["provider"] = provider, ["modelId"] = modelId };
    }

    public static string OwnerOrigin(string value)
    {
        Uri uri;
        try { uri = new Uri(value, UriKind.Absolute); }
        catch { throw new InvalidOperationException("Invalid URL; use an http(s) origin"); }
        if (uri.Scheme is not ("http" or "https") || !string.IsNullOrEmpty(uri.UserInfo) ||
            (uri.AbsolutePath != "/" && uri.AbsolutePath != "") || uri.Query.Length > 0 || uri.Fragment.Length > 0)
            throw new InvalidOperationException("Use an http(s) origin URL without credentials, path or query");
        var host = uri.Host.ToLowerInvariant();
        if (uri.Scheme != "https" && host is not ("127.0.0.1" or "localhost" or "[::1]"))
            throw new InvalidOperationException("Remote connections require HTTPS");
        return uri.GetComponents(UriComponents.SchemeAndServer, UriFormat.UriEscaped).TrimEnd('/');
    }

    public static string OwnerLinkToken(string value, string origin)
    {
        Uri link, originUri;
        try { link = new Uri(value.Trim(), UriKind.Absolute); originUri = new Uri(origin, UriKind.Absolute); }
        catch { throw new InvalidOperationException("Invalid owner link"); }
        var sameOrigin = $"{link.Scheme}://{link.Authority}" == $"{originUri.Scheme}://{originUri.Authority}";
        if (!sameOrigin || !string.IsNullOrEmpty(link.UserInfo) || link.AbsolutePath != "/owner" ||
            link.Query.Length > 0 || !Regex.IsMatch(link.Fragment, "^#[a-f0-9]{64}$"))
            throw new InvalidOperationException("Use an owner link for this origin with its token in the fragment");
        return link.Fragment[1..];
    }

    public static string LocalOwnerProof(string key, int port, string challenge)
    {
        using var hmac = new HMACSHA256(Encoding.UTF8.GetBytes(key));
        return Convert.ToHexString(hmac.ComputeHash(Encoding.UTF8.GetBytes($"p2-local-owner:{port}:{challenge}"))).ToLowerInvariant();
    }

    public const int MaxTerminalFrame = 64 * 1024;
    public static readonly HashSet<string> BaseModes = new() { "25", "2004", "2026", "1049", "7" };
    public static readonly HashSet<string> MouseModes = new() { "1000", "1002", "1006", "1004" };
    private static bool AllowedCsi(string body, string final, HashSet<string> modes)
    {
        if (body.Length > 128) return false;
        if (final is "h" or "l") return body.StartsWith('?') && modes.Contains(body[1..]);
        if (final == "m") return Regex.IsMatch(body, @"^[\d;:]*$") && !Regex.IsMatch(body, @"\d{5}");
        if (!Regex.IsMatch(body, @"^[\d;]*$") || Regex.IsMatch(body, @"\d{5}")) return false;
        if ("ABCDEFGHfd".Contains(final)) return body.Split(';').Length <= (("Hf".Contains(final)) ? 2 : 1);
        if (final is "J" or "K") return Regex.IsMatch(body, "^[012]?$");
        if (final == "r") return Regex.IsMatch(body, @"^(?:\d{1,4};\d{1,4})?$");
        return final is "s" or "u" && body.Length == 0;
    }
    public static string FilterTerminalOutput(string input, HashSet<string>? modes = null)
    {
        modes ??= BaseModes;
        if (input.Length > MaxTerminalFrame || Encoding.UTF8.GetByteCount(input) > MaxTerminalFrame)
            throw new ArgumentException("TUI output frame exceeds 64 KiB");
        var output = new StringBuilder();
        for (var i = 0; i < input.Length; i++)
        {
            var code = (int)input[i];
            if (code == 27 || (code >= 0x80 && code <= 0x9f))
            {
                var introducer = input[i];
                if (code == 27) introducer = ++i < input.Length ? input[i] : '\0';
                if (introducer == '[' || code == 0x9b)
                {
                    var start = i + 1;
                    while (i + 1 < input.Length && input[i + 1] >= 0x20 && input[i + 1] <= 0x3f) i++;
                    var final = ++i < input.Length ? input[i].ToString() : "";
                    var body = input[start..Math.Min(i, input.Length)];
                    if (code == 27 && final.Length > 0 && AllowedCsi(body, final, modes)) output.Append("\x1b[").Append(body).Append(final);
                }
                else if ((introducer is ']' or 'P' or 'X' or '^' or '_') || code is 0x90 or 0x98 or 0x9d or 0x9e or 0x9f)
                {
                    while (++i < input.Length)
                    {
                        if (input[i] == 0x9c || input[i] == 7) break;
                        if (input[i] == '\x1b' && i + 1 < input.Length && input[i + 1] == '\\') { i++; break; }
                    }
                }
                else if (code == 27)
                {
                    while (i < input.Length && input[i] >= 0x20 && input[i] <= 0x2f) i++;
                }
                continue;
            }
            if (code == 9 || code == 10 || code == 13 || (code >= 0x20 && code != 0x7f)) output.Append(input[i]);
        }
        return output.ToString();
    }

    public static string[] ParseAllowedHosts(string? value) =>
        (value ?? "").Split(',').Select(h => h.Trim().ToLowerInvariant()).Where(h => h.Length > 0).ToArray();

    public sealed class Request
    {
        public required string Method { get; init; }
        public string Url { get; init; } = "/";
        public required string LocalAddress { get; init; }
        public int LocalPort { get; init; }
        public Dictionary<string, string> Headers { get; init; } = new(StringComparer.OrdinalIgnoreCase);
        public static Request FromJson(JsonObject o)
        {
            var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (PiJson.Obj(o, "headers") is { } ho)
                foreach (var (k, v) in ho)
                    if (v is not null) headers[k] = PiJson.Str(ho, k) ?? "";
            var sock = PiJson.Obj(o, "socket");
            return new Request
            {
                Method = PiJson.Str(o, "method") ?? "GET",
                Url = PiJson.Str(o, "url") ?? "/",
                LocalAddress = PiJson.Str(sock, "localAddress") ?? "",
                LocalPort = (int)(PiJson.Long(sock, "localPort") ?? 0),
                Headers = headers,
            };
        }
    }
    public sealed record RequestOrigin(string Origin, bool Remote, int Port, string? RelayShellOrigin = null);

    public static RequestOrigin? GetRequestOrigin(Request request, IReadOnlyList<string> allowedHosts)
    {
        var port = request.LocalPort;
        if (request.LocalAddress != "127.0.0.1") return null;
        var host = request.Headers.TryGetValue("host", out var h) ? h.ToLowerInvariant() : "";
        if (host == $"127.0.0.1:{port}" || host == $"localhost:{port}")
        {
            if (request.Headers.ContainsKey("x-p2-proxy-secret") || request.Headers.ContainsKey("x-forwarded-for") ||
                request.Headers.ContainsKey("x-forwarded-host") || request.Headers.ContainsKey("x-forwarded-proto") ||
                request.Headers.ContainsKey("forwarded"))
                return null;
            return new RequestOrigin($"http://{host}", false, port);
        }
        if (allowedHosts.Contains(host)) return new RequestOrigin($"https://{host}", true, port);
        return null;
    }
    public static bool SameOrigin(Request request, RequestOrigin origin) =>
        !request.Headers.TryGetValue("origin", out var o) || o == origin.Origin;
    private static readonly HashSet<string> Frames = new() { "iframe", "frame", "embed", "object", "fencedframe" };
    public static bool ForeignBrowserRequest(Request request)
    {
        request.Headers.TryGetValue("sec-fetch-site", out var site);
        if (site is not null && site is not ("same-origin" or "none")) return true;
        request.Headers.TryGetValue("sec-fetch-dest", out var dest);
        return dest is not null && Frames.Contains(dest) && site != "same-origin";
    }
    public static bool CrossSiteRead(Request request)
    {
        request.Headers.TryGetValue("sec-fetch-site", out var site);
        request.Headers.TryGetValue("sec-fetch-mode", out var mode);
        request.Headers.TryGetValue("sec-fetch-dest", out var dest);
        return site == "cross-site" && !((request.Method == "GET" || request.Method == "HEAD") && mode == "navigate" && dest == "document");
    }
    private static readonly Regex Page = new(@"^/(?:$|s/|list/|new$|join/|owner$)");
    public static bool PageNavigation(Request request)
    {
        request.Headers.TryGetValue("sec-fetch-dest", out var dest);
        request.Headers.TryGetValue("sec-fetch-mode", out var mode);
        if (request.Method != "GET" || mode != "navigate" || (dest != "document" && dest != "empty")) return false;
        var path = Uri.TryCreate(request.Url, UriKind.Absolute, out var abs) ? abs.AbsolutePath : request.Url.Split('?')[0];
        return Page.IsMatch(path.Length == 0 ? "/" : path);
    }
    public static string ContentSecurityPolicy(string nonce, RequestOrigin? origin)
    {
        var socketOrigin = origin is null ? "" : Regex.Replace(origin.Origin, "^http", "ws");
        var parts = new List<string>
        {
            "default-src 'none'",
            $"script-src 'self' 'nonce-{nonce}' 'wasm-unsafe-eval'",
            $"connect-src 'self' {socketOrigin}".TrimEnd(),
            "style-src 'self' 'unsafe-inline'",
            "img-src 'self' data: blob:",
            "media-src 'self' data: blob:",
            "font-src 'self' data:",
            "worker-src 'self' blob:",
            "manifest-src 'self'",
            "frame-src 'self'",
            "base-uri 'none'",
            "form-action 'none'",
            $"frame-ancestors {origin?.RelayShellOrigin ?? "'none'"}",
        };
        return string.Join("; ", parts);
    }
}
