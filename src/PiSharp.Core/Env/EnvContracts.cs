using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using PiSharp.Core.Json;

namespace PiSharp.Core.Env;

public sealed class RemoteError : Exception
{
    public string Code { get; }
    public string? Path { get; }
    public JsonObject Fields { get; }
    public bool IsLost => Fields["lost"]?.GetValue<bool>() == true;
    public RemoteError(JsonObject fields) : base(fields["message"] is JsonValue mv && mv.TryGetValue<string>(out var s) ? s : "Remote operation failed")
    {
        Fields = (JsonObject)fields.DeepClone();
        Code = fields["code"] is JsonValue cv && cv.TryGetValue<string>(out var c) ? c : "unknown";
        if (fields["path"] is JsonValue pv && pv.TryGetValue<string>(out var p)) Path = p;
    }
}

public sealed record PiFolders(string Config, string Data, string State, string Cache);
public sealed record EnvPaths(string Data, string State, string Tools);

public static class EnvPathsLogic
{
    private static string PosixJoin(params string[] parts)
    {
        var result = "";
        foreach (var raw in parts)
        {
            var part = raw ?? "";
            if (part.Length == 0) continue;
            if (result.Length == 0) result = part;
            else if (result.EndsWith('/')) result += part.TrimStart('/');
            else if (part.StartsWith('/')) result += part;
            else result += "/" + part;
        }
        return result;
    }
    private static string Win32Join(params string[] parts)
    {
        var result = "";
        foreach (var raw in parts)
        {
            var part = raw ?? "";
            if (part.Length == 0) continue;
            if (result.Length == 0) result = part;
            else if (result.EndsWith('\\')) result += part.TrimStart('\\');
            else result += "\\" + part.TrimStart('\\');
        }
        return result;
    }
    private static bool PosixAbsolute(string? v) => !string.IsNullOrEmpty(v) && v.StartsWith('/');
    private static bool WinAbsolute(string? v)
    {
        if (string.IsNullOrEmpty(v)) return false;
        if (v.StartsWith("\\\\") || v.StartsWith("//")) return true;
        return v.Length >= 3 && char.IsLetter(v[0]) && v[1] == ':' && (v[2] == '\\' || v[2] == '/');
    }
    private static string AbsoluteOr(bool win, string? value, string fallback) =>
        (win ? WinAbsolute(value) : PosixAbsolute(value)) ? value! : fallback;

    public static PiFolders PiFoldersOn(string platform, IReadOnlyDictionary<string, string?> env, string home)
    {
        if (platform == "darwin")
        {
            var library = PosixJoin(home, "Library");
            return new PiFolders(PosixJoin(home, ".config", "pi"), PosixJoin(library, "Application Support", "Pi"),
                PosixJoin(library, "Logs", "Pi"), PosixJoin(library, "Caches", "Pi"));
        }
        if (platform == "win32")
        {
            var roaming = AbsoluteOr(true, env.GetValueOrDefault("APPDATA"), Win32Join(home, "AppData", "Roaming"));
            var local = Win32Join(AbsoluteOr(true, env.GetValueOrDefault("LOCALAPPDATA"), Win32Join(home, "AppData", "Local")), "Pi");
            return new PiFolders(Win32Join(roaming, "Pi"), local, Win32Join(local, "Logs"), Win32Join(local, "Cache"));
        }
        string Base(string variable, string fallback) => PosixJoin(AbsoluteOr(false, env.GetValueOrDefault(variable), PosixJoin(home, fallback)), "pi");
        return new PiFolders(
            Base("XDG_CONFIG_HOME", ".config"),
            Base("XDG_DATA_HOME", ".local/share"),
            Base("XDG_STATE_HOME", ".local/state"),
            Base("XDG_CACHE_HOME", ".cache"));
    }

    public static EnvPaths EnvPathsOn(string platform, IReadOnlyDictionary<string, string?> env, string home)
    {
        var folders = PiFoldersOn(platform, platform == "win32" ? env : new Dictionary<string, string?>(), home);
        var titled = platform is "darwin" or "win32";
        var join = platform == "win32" ? (Func<string[], string>)(parts => Win32Join(parts)) : parts => PosixJoin(parts);
        return new EnvPaths(
            join(new[] { folders.Data, titled ? "Env" : "env" }),
            join(new[] { folders.State, titled ? "Env" : "env" }),
            join(new[] { folders.Data, titled ? "Tools" : "tools" }));
    }

    public static EnvPaths RemoteToolsDir(string platform, string home, string? dataHome)
    {
        var p = platform == "windows" ? "win32" : platform;
        var env = dataHome is null ? new Dictionary<string, string?>() : new Dictionary<string, string?> { ["LOCALAPPDATA"] = dataHome };
        return EnvPathsOn(p, env, home);
    }
}

public static class SshLogic
{
    private static string JsString(string value) => "\"" + value.Replace("\\", "\\\\").Replace("\"", "\\\"").Replace("\n", "\\n").Replace("\r", "\\r").Replace("\t", "\\t") + "\"";
    private static void CheckField(string name, string value)
    {
        if (value.Length == 0 || value.StartsWith('-') || Regex.IsMatch(value, @"[\s\x00-\x1f\x7f]"))
            throw new InvalidOperationException($"Invalid {name}: {JsString(value)}");
    }
    private static string ConfigPath(string name, string path)
    {
        if (path.Length == 0 || Regex.IsMatch(path, "[\"\x00-\x1f\x7f]"))
            throw new InvalidOperationException($"Invalid {name}: {JsString(path)}");
        return "\"" + path.Replace("%", "%%") + "\"";
    }
    private static IEnumerable<string> Option(string setting) { yield return "-o"; yield return setting; }

    public static List<string> SshArguments(JsonObject target, bool strictHostKeys = true, string? knownHostsOverride = null)
    {
        var host = PiJson.Str(target, "host") ?? "";
        var hostKeyAlias = PiJson.Str(target, "hostKeyAlias") ?? "";
        CheckField("host", host);
        CheckField("host key alias", hostKeyAlias);
        var user = PiJson.Str(target, "user");
        if (user is not null) CheckField("user", user);
        double? portD = PiJson.Double(target, "port");
        if (target["port"] is not null)
        {
            if (portD is null || Math.Floor(portD.Value) != portD.Value || portD < 1 || portD > 65535)
                throw new InvalidOperationException($"Invalid port: {portD?.ToString() ?? "null"}");
        }
        var knownHosts = knownHostsOverride ?? PiJson.Str(target, "knownHostsFile") ?? "";
        var args = new List<string>();
        var configFile = PiJson.Str(target, "configFile");
        if (configFile is not null) { args.Add("-F"); args.Add(configFile); }
        args.AddRange(new[] { "-T", "-a", "-x" });
        void AddOpt(string s) { args.Add("-o"); args.Add(s); }
        AddOpt("BatchMode=yes");
        AddOpt("ClearAllForwardings=yes");
        AddOpt("ForwardAgent=no");
        AddOpt("ForwardX11=no");
        AddOpt("ControlMaster=no");
        var controlPath = PiJson.Str(target, "controlPath");
        AddOpt("ControlPath=" + (controlPath is null ? "none" : ConfigPath("control path", controlPath)));
        AddOpt("RemoteCommand=none");
        AddOpt("PermitLocalCommand=no");
        AddOpt("SendEnv=-*");
        AddOpt("ConnectTimeout=15");
        AddOpt("ServerAliveInterval=15");
        AddOpt("StrictHostKeyChecking=" + (strictHostKeys ? "yes" : "accept-new"));
        AddOpt("UserKnownHostsFile=" + ConfigPath("known hosts file", knownHosts));
        AddOpt("GlobalKnownHostsFile=none");
        AddOpt("IgnoreUnknown=KnownHostsCommand");
        AddOpt("KnownHostsCommand=none");
        AddOpt("VerifyHostKeyDNS=no");
        AddOpt("UpdateHostKeys=no");
        AddOpt("HashKnownHosts=no");
        AddOpt("HostKeyAlias=" + hostKeyAlias);
        if (user is not null) { args.Add("-l"); args.Add(user); }
        if (portD is not null) { args.Add("-p"); args.Add(((int)portD.Value).ToString()); }
        var identityFile = PiJson.Str(target, "identityFile");
        if (identityFile is not null)
        {
            AddOpt("IdentityFile=" + ConfigPath("identity file", identityFile));
            AddOpt("IdentitiesOnly=yes");
        }
        var identityAgent = PiJson.Str(target, "identityAgent");
        if (identityAgent is not null)
        {
            AddOpt("IdentityAgent=" + ConfigPath("identity agent", identityAgent));
            AddOpt("PreferredAuthentications=publickey");
            AddOpt("GSSAPIAuthentication=no");
            AddOpt("HostbasedAuthentication=no");
            AddOpt("PKCS11Provider=none");
            AddOpt("AddKeysToAgent=no");
        }
        args.Add("--");
        args.Add(host);
        return args;
    }
}

public static class HostKeyLogic
{
    private static string JsString(string value) => "\"" + value.Replace("\\", "\\\\").Replace("\"", "\\\"").Replace("\n", "\\n").Replace("\r", "\\r").Replace("\t", "\\t") + "\"";
    public static void CheckLine(string alias, string line)
    {
        var parts = Regex.Split(line.Trim(), @"\s+");
        var host = parts.Length > 0 ? parts[0] : "";
        var type = parts.Length > 1 ? parts[1] : null;
        var key = parts.Length > 2 ? parts[2] : null;
        if (host != alias || type is null || key is null ||
            !Regex.IsMatch(type, @"^(ssh-[a-z0-9-]+|ecdsa-sha2-[a-z0-9-]+|sk-[a-z0-9@.-]+)$") ||
            !Regex.IsMatch(key, @"^[A-Za-z0-9+/]+={0,2}$"))
            throw new InvalidOperationException($"Not a host key line for {alias}: {JsString(line)}");
    }

    public static bool Accept(string knownHostsFile, string alias, string host, IReadOnlyList<string> lines)
    {
        foreach (var line in lines) CheckLine(alias, line);
        var existing = File.Exists(knownHostsFile) ? File.ReadAllLines(knownHostsFile).Where(l => l.Length > 0).ToList() : new List<string>();
        var trusted = new Dictionary<string, string>();
        foreach (var line in existing)
        {
            var t = Regex.Split(line.Trim(), @"\s+");
            if (t.Length >= 3 && t[0] == alias) trusted[t[1]] = t[2];
        }
        var added = new List<string>();
        foreach (var raw in lines)
        {
            var line = raw.Trim();
            var t = Regex.Split(line, @"\s+");
            var type = t[1]; var key = t[2];
            if (trusted.TryGetValue(type, out var known))
            {
                if (known == key) continue;
                throw new InvalidOperationException($"The {type} host key of {host} changed; forget the old key first");
            }
            trusted[type] = key; added.Add(line);
        }
        var dir = Path.GetDirectoryName(Path.GetFullPath(knownHostsFile));
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        var all = existing.Concat(added).ToList();
        File.WriteAllText(knownHostsFile, all.Count == 0 ? "" : string.Join("\n", all) + "\n");
        return added.Count > 0;
    }

    public static void Forget(string knownHostsFile, string alias)
    {
        if (!File.Exists(knownHostsFile)) return;
        var existing = File.ReadAllLines(knownHostsFile).Where(l => l.Length > 0).ToList();
        var kept = existing.Where(line => Regex.Split(line.Trim(), @"\s+")[0] != alias).ToList();
        File.WriteAllText(knownHostsFile, kept.Count == 0 ? "" : string.Join("\n", kept) + "\n");
    }
}

public sealed class EnvTransportEvents
{
    public required Action<byte[]> Data { get; init; }
    public required Action<string> Log { get; init; }
    public required Action<object> End { get; init; }
}

public interface IEnvTransport
{
    void Write(byte[] data);
    Task CloseAsync();
}

public sealed class EnvConnectionOptions
{
    public Func<string, EnvTransportEvents, CancellationToken, Task<IEnvTransport>>? TransportFactory { get; init; }
    public IReadOnlyList<string>? Command { get; init; }
    public Action<string>? OnLog { get; init; }
}

public sealed class EnvReply
{
    public required JsonObject Json { get; init; }
    public required byte[] Payload { get; init; }
    public int Session { get; init; }
}

public sealed class EnvConnection : IAsyncDisposable
{
    private const int RequestType = 1, ResultType = 2, ErrorType = 3, EventType = 4, CancelType = 5, PingType = 6;
    private const int MaxFrame = 16 * 1024 * 1024;
    private sealed class Pending
    {
        public required TaskCompletionSource<EnvReply> Completion { get; init; }
        public Action<JsonObject, byte[]>? OnEvent { get; init; }
    }
    private sealed class SessionState
    {
        public int Id; public string Token = ""; public IEnvTransport? Transport; public bool Live = true; public bool Synced;
        public List<byte> Buffer = new(); public Dictionary<int, Pending> Pending = new();
    }
    private readonly EnvConnectionOptions _options;
    private SessionState? _session;
    private Task<(JsonObject Info, SessionState Session)>? _ready;
    private int _sessions;
    private int _nextId = 1;
    private bool _closed;
    private readonly CancellationTokenSource _life = new();

    public EnvConnection(EnvConnectionOptions options) { _options = options; }

    public static byte[] EncodeFrame(int type, int id, JsonObject json, byte[]? payload = null)
    {
        payload ??= Array.Empty<byte>();
        var jsonBytes = Encoding.UTF8.GetBytes(PiJson.Stringify(json));
        var frame = new byte[13 + jsonBytes.Length + payload.Length];
        BinaryPrimitives.WriteUInt32BigEndian(frame.AsSpan(0, 4), (uint)(9 + jsonBytes.Length + payload.Length));
        frame[4] = (byte)type;
        BinaryPrimitives.WriteUInt32BigEndian(frame.AsSpan(5, 4), (uint)id);
        BinaryPrimitives.WriteUInt32BigEndian(frame.AsSpan(9, 4), (uint)jsonBytes.Length);
        Buffer.BlockCopy(jsonBytes, 0, frame, 13, jsonBytes.Length);
        Buffer.BlockCopy(payload, 0, frame, 13 + jsonBytes.Length, payload.Length);
        return frame;
    }

    private async Task<(JsonObject Info, SessionState Session)> ConnectAsync(CancellationToken ct)
    {
        if (_closed) throw ClosedError();
        if (_ready is null)
        {
            var task = StartAsync(ct);
            _ready = task;
            _ = task.ContinueWith(t => { if (t.IsFaulted && ReferenceEquals(_ready, task)) _ready = null; });
        }
        return await _ready;
    }

    private static RemoteError ClosedError() => new(new JsonObject { ["code"] = "unknown", ["message"] = "Connection closed" });
    private static RemoteError Lost(string message) => new(new JsonObject { ["code"] = "unknown", ["message"] = message, ["lost"] = true });
    private static RemoteError AbortedError() => new(new JsonObject { ["code"] = "aborted", ["message"] = "aborted" });

    private async Task<(JsonObject Info, SessionState Session)> StartAsync(CancellationToken ct)
    {
        if (_options.TransportFactory is null) throw new RemoteError(new JsonObject { ["code"] = "spawn_error", ["message"] = "No transport", ["lost"] = true });
        var tokenBytes = RandomNumberGenerator.GetBytes(16);
        var token = Convert.ToHexString(tokenBytes).ToLowerInvariant();
        var session = new SessionState { Id = ++_sessions, Token = token };
        var events = new EnvTransportEvents
        {
            Data = chunk => OnData(session, chunk),
            Log = text => _options.OnLog?.Invoke(text),
            End = reason =>
            {
                var error = reason is string s ? Lost(s) : reason is RemoteError re ? re : Lost(reason?.ToString() ?? "connection ended");
                Teardown(session, error);
            },
        };
        try
        {
            session.Transport = await _options.TransportFactory(token, events, _life.Token);
        }
        catch (Exception ex) when (ex is not RemoteError re2)
        {
            throw new RemoteError(new JsonObject { ["code"] = "spawn_error", ["message"] = ex.Message, ["lost"] = true });
        }
        if (_closed) { await session.Transport!.CloseAsync(); throw ClosedError(); }
        _session = session;
        var hello = await SendAsync(session, "hello", new JsonObject { ["protocol"] = 1 }, null, null, null, CancellationToken.None);
        var info = hello.Json;
        if (PiJson.Double(info, "protocol") != 1) throw Lost($"Unsupported protocol {info["protocol"]}");
        return (info, session);
    }

    public async Task<JsonObject> InfoAsync(CancellationToken ct = default) => (await ConnectAsync(ct)).Info;
    public async Task<int> SessionIdAsync() => (await ConnectAsync(CancellationToken.None)).Session.Id;

    public async Task<EnvReply> RequestAsync(string op, JsonObject json, byte[]? payload = null, CancellationToken ct = default,
        Action<JsonObject, byte[]>? onEvent = null, Action<int, int>? onStart = null, int? sessionId = null)
    {
        if (sessionId is not null)
        {
            if (_session is null || _session.Id != sessionId.Value || !_session.Live) throw Lost("pi-env connection lost");
            return await SendAsync(_session, op, json, payload, onEvent, onStart, ct);
        }
        var (_, session) = await ConnectAsync(ct);
        return await SendAsync(session, op, json, payload, onEvent, onStart, ct);
    }

    public void Kill(int id, int sessionId)
    {
        if (_session is { Live: true } s && s.Id == sessionId)
            s.Transport?.Write(EncodeFrame(CancelType, id, new JsonObject { ["mode"] = "kill" }));
    }

    private Task<EnvReply> SendAsync(SessionState session, string op, JsonObject json, byte[]? payload, Action<JsonObject, byte[]>? onEvent, Action<int, int>? onStart, CancellationToken ct)
    {
        if (!session.Live) return Task.FromException<EnvReply>(Lost("pi-env connection lost"));
        var id = _nextId++;
        var tcs = new TaskCompletionSource<EnvReply>(TaskCreationOptions.RunContinuationsAsynchronously);
        var pending = new Pending { Completion = tcs, OnEvent = onEvent };
        session.Pending[id] = pending;
        var payloadJson = (JsonObject)json.DeepClone();
        payloadJson["op"] = op;
        onStart?.Invoke(id, session.Id);
        session.Transport?.Write(EncodeFrame(RequestType, id, payloadJson, payload));
        if (ct.IsCancellationRequested) { session.Pending.Remove(id); return Task.FromException<EnvReply>(AbortedError()); }
        return tcs.Task;
    }

    private void OnData(SessionState session, byte[] chunk)
    {
        if (!session.Live) return;
        session.Buffer.AddRange(chunk);
        if (!session.Synced)
        {
            var marker = Encoding.UTF8.GetBytes($"PI-ENV {session.Token}\n");
            var idx = IndexOf(session.Buffer, marker);
            if (idx == -1)
            {
                if (session.Buffer.Count > 1024 * 1024) session.Buffer.RemoveRange(0, session.Buffer.Count - marker.Length);
                return;
            }
            var noise = Encoding.UTF8.GetString(session.Buffer.GetRange(0, idx).ToArray()).Trim();
            if (noise.Length > 0) _options.OnLog?.Invoke(noise);
            session.Buffer.RemoveRange(0, idx + marker.Length);
            session.Synced = true;
        }
        while (session.Live && session.Buffer.Count >= 4)
        {
            var length = BinaryPrimitives.ReadUInt32BigEndian(session.Buffer.GetRange(0, 4).ToArray());
            if (length < 9 || length > MaxFrame) { Teardown(session, Lost("Corrupt frame from pi-env")); return; }
            if (session.Buffer.Count < 4 + length) return;
            var body = session.Buffer.GetRange(4, (int)length).ToArray();
            var type = body[0];
            var id = (int)BinaryPrimitives.ReadUInt32BigEndian(body.AsSpan(1, 4));
            var jsonLength = (int)BinaryPrimitives.ReadUInt32BigEndian(body.AsSpan(5, 4));
            JsonObject? json = null;
            try
            {
                if (9 + jsonLength > length) throw new Exception();
                var parsed = PiJson.Parse(Encoding.UTF8.GetString(body, 9, jsonLength)) as JsonObject ?? throw new Exception();
                json = parsed;
            }
            catch { Teardown(session, Lost("Corrupt frame from pi-env")); return; }
            var payload = body.Skip(9 + jsonLength).ToArray();
            session.Buffer.RemoveRange(0, 4 + (int)length);
            Dispatch(session, type, id, json, payload);
        }
    }

    private void Dispatch(SessionState session, int type, int id, JsonObject json, byte[] payload)
    {
        session.Pending.TryGetValue(id, out var pending);
        if (type == EventType) { pending?.OnEvent?.Invoke(json, payload); return; }
        if (type != ResultType && type != ErrorType) return;
        if (pending is null) return;
        session.Pending.Remove(id);
        if (type == ResultType)
            pending.Completion.TrySetResult(new EnvReply { Json = json, Payload = payload, Session = session.Id });
        else pending.Completion.TrySetException(new RemoteError(json));
    }

    private void Teardown(SessionState session, Exception error)
    {
        if (!session.Live) return;
        session.Live = false;
        if (ReferenceEquals(_session, session)) { _session = null; _ready = null; }
        try { session.Transport?.CloseAsync().GetAwaiter().GetResult(); } catch { }
        var pending = session.Pending.Values.ToList();
        session.Pending.Clear();
        foreach (var p in pending) p.Completion.TrySetException(error);
    }

    public async ValueTask DisposeAsync()
    {
        if (_closed) return;
        _closed = true;
        _life.Cancel();
        if (_session is not null) Teardown(_session, ClosedError());
        if (_ready is not null) { try { await _ready; } catch { } }
    }

    private static int IndexOf(List<byte> haystack, byte[] needle)
    {
        for (var i = 0; i + needle.Length <= haystack.Count; i++)
        {
            var found = true;
            for (var j = 0; j < needle.Length; j++) if (haystack[i + j] != needle[j]) { found = false; break; }
            if (found) return i;
        }
        return -1;
    }
}
