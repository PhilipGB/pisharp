using System.Buffers.Binary;
using System.Text;
using System.Text.Json.Nodes;
using PiSharp.Core.Env;
using PiSharp.Core.Json;

static class ProbeEnv
{
    private static JsonObject Fields(JsonObject? fields)
    {
        var result = new JsonObject();
        if (fields is null) return result;
        foreach (var kv in fields) result[kv.Key] = kv.Value?.DeepClone();
        return result;
    }

    private static Dictionary<string, string?> Env(JsonObject? obj)
    {
        var d = new Dictionary<string, string?>();
        if (obj is null) return d;
        foreach (var kv in obj)
        {
            if (kv.Value is null) d[kv.Key] = null;
            else if (kv.Value is JsonValue v && v.TryGetValue<string>(out var s)) d[kv.Key] = s;
        }
        return d;
    }

    private static JsonObject PathsJson(EnvPaths p) => new() { ["data"] = p.Data, ["state"] = p.State, ["tools"] = p.Tools };
    private static JsonObject FoldersJson(PiFolders f) => new() { ["config"] = f.Config, ["data"] = f.Data, ["state"] = f.State, ["cache"] = f.Cache };

    private sealed class FakeTransport : IEnvTransport
    {
        private readonly EnvTransportEvents _events;
        private readonly string _token;
        private byte[] _buffer = Array.Empty<byte>();
        private bool _firstData = true;
        public bool Closed { get; private set; }
        public List<JsonObject> Writes { get; } = new();
        private static readonly JsonObject Info = new()
        {
            ["protocol"] = 1, ["version"] = "1.0.0", ["os"] = "linux", ["arch"] = "x86_64", ["home"] = "/home/u",
            ["tmpdir"] = "/tmp", ["separator"] = "/", ["cwd"] = "/home/u", ["driveCwds"] = new JsonObject(), ["pid"] = 42,
            ["features"] = new JsonArray("listFiles"),
        };
        public FakeTransport(string token, EnvTransportEvents events) { _token = token; _events = events; }
        private static byte[] Encode(int type, int id, JsonObject json, byte[]? payload = null) => EnvConnection.EncodeFrame(type, id, json, payload);
        private void Send(int type, int id, JsonObject json, byte[]? payload = null) => _events.Data(Encode(type, id, json, payload));
        public void Write(byte[] data)
        {
            var combined = new byte[_buffer.Length + data.Length];
            Buffer.BlockCopy(_buffer, 0, combined, 0, _buffer.Length);
            Buffer.BlockCopy(data, 0, combined, _buffer.Length, data.Length);
            _buffer = combined;
            while (_buffer.Length >= 4)
            {
                var length = BinaryPrimitives.ReadUInt32BigEndian(_buffer.AsSpan(0, 4));
                if (_buffer.Length < 4 + length) break;
                var body = _buffer.Skip(4).Take((int)length).ToArray();
                _buffer = _buffer.Skip(4 + (int)length).ToArray();
                var type = body[0];
                var id = (int)BinaryPrimitives.ReadUInt32BigEndian(body.AsSpan(1, 4));
                var jsonLength = (int)BinaryPrimitives.ReadUInt32BigEndian(body.AsSpan(5, 4));
                var json = PiJson.Parse(Encoding.UTF8.GetString(body, 9, jsonLength)) as JsonObject ?? new JsonObject();
                var payload = body.Skip(9 + jsonLength).ToArray();
                Writes.Add(new JsonObject
                {
                    ["type"] = type, ["id"] = id, ["json"] = json.DeepClone(), ["payload"] = Convert.ToBase64String(payload),
                });
                if (type != 1) continue;
                var op = PiJson.Str(json, "op");
                if (op == "hello")
                {
                    var prefix = _firstData ? Encoding.UTF8.GetBytes($"boot banner\nPI-ENV {_token}\n") : Array.Empty<byte>();
                    _firstData = false;
                    var frame = Encode(2, id, Info);
                    var chunk = new byte[prefix.Length + frame.Length];
                    Buffer.BlockCopy(prefix, 0, chunk, 0, prefix.Length);
                    Buffer.BlockCopy(frame, 0, chunk, prefix.Length, frame.Length);
                    _events.Data(chunk);
                }
                else if (op == "echo")
                {
                    Send(4, id, new JsonObject { ["event"] = "progress", ["n"] = 1 }, Encoding.UTF8.GetBytes("abc"));
                    Send(4, id, new JsonObject { ["event"] = "progress", ["n"] = 2 });
                    Send(2, id, new JsonObject { ["ok"] = true, ["echo"] = json["value"]?.DeepClone() }, Encoding.UTF8.GetBytes("xyz"));
                }
                else if (op == "fail")
                {
                    Send(3, id, new JsonObject { ["code"] = "ENOENT", ["message"] = "no such file", ["path"] = json["path"]?.DeepClone() ?? "/x" });
                }
            }
        }
        public Task CloseAsync() { Closed = true; return Task.CompletedTask; }
    }

    public static JsonNode Run(JsonObject input)
    {
        var cases = new JsonArray();
        foreach (var c in (input["cases"] as JsonArray ?? new JsonArray()).OfType<JsonObject>())
        {
            var name = PiJson.Str(c, "name") ?? "";
            var kind = PiJson.Str(c, "kind");
            JsonNode? value = null;
            if (kind == "paths")
            {
                var platform = PiJson.Str(c, "platform") ?? "";
                var env = Env(c["env"] as JsonObject);
                var home = PiJson.Str(c, "home") ?? "";
                var folders = EnvPathsLogic.PiFoldersOn(platform, env, home);
                var paths = EnvPathsLogic.EnvPathsOn(platform, env, home);
                var remote = EnvPathsLogic.RemoteToolsDir(platform, home, PiJson.Str(c, "dataHome"));
                value = new JsonObject { ["folders"] = FoldersJson(folders), ["env"] = PathsJson(paths), ["remoteTools"] = remote.Tools };
            }
            else if (kind == "sshArgs")
            {
                try
                {
                    var args = SshLogic.SshArguments(c["target"] as JsonObject ?? new JsonObject(), c["strict"]?.GetValue<bool>() ?? true, PiJson.Str(c, "knownHostsFile"));
                    value = new JsonObject { ["ok"] = true, ["args"] = new JsonArray(args.Select(a => (JsonNode?)JsonValue.Create(a)).ToArray()) };
                }
                catch (Exception ex) { value = new JsonObject { ["ok"] = false, ["error"] = ex.Message }; }
            }
            else if (kind == "nodePlatform")
            {
                var os = PiJson.Str(c, "os") ?? "";
                var arch = PiJson.Str(c, "arch") ?? "";
                var platforms = new Dictionary<string, string> { ["windows"] = "win32", ["macos"] = "darwin" };
                var archs = new Dictionary<string, string> { ["x86_64"] = "x64", ["aarch64"] = "arm64", ["x86"] = "ia32" };
                value = new JsonObject { ["platform"] = platforms.GetValueOrDefault(os, os), ["arch"] = archs.GetValueOrDefault(arch, arch) };
            }
            else if (kind == "remoteError")
            {
                var e = new RemoteError(Fields(c["fields"] as JsonObject));
                value = new JsonObject { ["name"] = "RemoteError", ["message"] = e.Message, ["code"] = e.Code, ["path"] = e.Path, ["lost"] = e.IsLost };
            }
            else if (kind == "hostkey")
            {
                var file = PiJson.Str(c, "file") ?? "";
                var results = new JsonArray();
                foreach (var step in (c["steps"] as JsonArray ?? new JsonArray()).OfType<JsonObject>())
                {
                    var op = PiJson.Str(step, "op");
                    var host = PiJson.Str(step, "host") ?? "";
                    var alias = PiJson.Str(step, "alias") ?? "";
                    JsonObject entry;
                    try
                    {
                        if (op == "accept")
                        {
                            var lines = (step["lines"] as JsonArray)?.Select(l => l?.GetValue<string>() ?? "").ToList() ?? new List<string>();
                            HostKeyLogic.Accept(file, alias, host, lines);
                            entry = new JsonObject { ["ok"] = true };
                        }
                        else if (op == "forget")
                        {
                            HostKeyLogic.Forget(file, alias);
                            entry = new JsonObject { ["ok"] = true };
                        }
                        else if (op == "read") entry = new JsonObject { ["ok"] = true };
                        else entry = new JsonObject { ["ok"] = true };
                        if (op == "read") entry["file"] = File.Exists(file) ? File.ReadAllText(file) : null;
                    }
                    catch (Exception ex)
                    {
                        entry = new JsonObject { ["ok"] = false, ["error"] = "Error: " + ex.Message };
                    }
                    if (op != "read" && step["read"]?.GetValue<bool>() == true)
                        entry["file"] = File.Exists(file) ? File.ReadAllText(file) : null;
                    results.Add(entry);
                }
                value = results;
            }
            else if (kind == "connection")
            {
                var logs = new List<string>();
                var writes = new List<JsonObject>();
                var eventsSeen = new List<JsonObject>();
                FakeTransport? fake = null;
                var conn = new EnvConnection(new EnvConnectionOptions
                {
                    OnLog = logs.Add,
                    TransportFactory = (token, events, ct) =>
                    {
                        fake = new FakeTransport(token, events);
                        return Task.FromResult<IEnvTransport>(fake);
                    },
                });
                var outObj = new JsonObject();
                outObj["info"] = conn.InfoAsync().GetAwaiter().GetResult();
                var sessionId = conn.SessionIdAsync().GetAwaiter().GetResult();
                outObj["sessionId"] = sessionId;
                var starts = new List<int>();
                var r1 = conn.RequestAsync("echo", new JsonObject { ["value"] = 7 }, Encoding.UTF8.GetBytes("req"), CancellationToken.None,
                    (j, p) => eventsSeen.Add(new JsonObject { ["json"] = j.DeepClone(), ["payload"] = Convert.ToBase64String(p) }),
                    (id, s) => starts.Add(id)).GetAwaiter().GetResult();
                outObj["echo"] = new JsonObject
                {
                    ["json"] = r1.Json.DeepClone(), ["payload"] = Convert.ToBase64String(r1.Payload), ["session"] = r1.Session,
                    ["starts"] = new JsonArray(starts.Select(i => (JsonNode?)new JsonObject { ["id"] = i, ["session"] = sessionId }).ToArray()),
                    ["events"] = new JsonArray(eventsSeen.Select(e => (JsonNode?)e.DeepClone()).ToArray()),
                };
                try
                {
                    conn.RequestAsync("fail", new JsonObject { ["path"] = "/missing" }).GetAwaiter().GetResult();
                    outObj["fail"] = null;
                }
                catch (RemoteError e)
                {
                    outObj["fail"] = new JsonObject { ["isRemote"] = true, ["name"] = "RemoteError", ["message"] = e.Message, ["code"] = e.Code, ["path"] = e.Path, ["lost"] = e.IsLost };
                }
                var r2 = conn.RequestAsync("echo", new JsonObject { ["value"] = 9 }, null, CancellationToken.None, null, null, sessionId).GetAwaiter().GetResult();
                outObj["echo2"] = new JsonObject { ["json"] = r2.Json.DeepClone(), ["payload"] = Convert.ToBase64String(r2.Payload) };
                try
                {
                    conn.RequestAsync("echo", new JsonObject(), null, CancellationToken.None, null, null, sessionId + 5).GetAwaiter().GetResult();
                    outObj["stale"] = null;
                }
                catch (RemoteError e)
                {
                    outObj["stale"] = new JsonObject { ["message"] = e.Message, ["code"] = e.Code, ["lost"] = e.IsLost };
                }
                conn.DisposeAsync().AsTask().GetAwaiter().GetResult();
                try
                {
                    conn.InfoAsync().GetAwaiter().GetResult();
                    outObj["closed"] = null;
                }
                catch (RemoteError e)
                {
                    outObj["closed"] = new JsonObject { ["message"] = e.Message, ["code"] = e.Code };
                }
                outObj["closedTransport"] = fake?.Closed ?? false;
                outObj["logs"] = new JsonArray(logs.Select(l => (JsonNode?)JsonValue.Create(l)).ToArray());
                outObj["writes"] = new JsonArray((fake?.Writes ?? new List<JsonObject>()).Select(w => (JsonNode?)w.DeepClone()).ToArray());
                value = outObj;
            }
            cases.Add(new JsonObject { ["name"] = name, ["value"] = value });
        }
        return new JsonObject { ["cases"] = cases };
    }
}
