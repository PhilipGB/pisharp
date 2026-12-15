using System.Text;
using System.Text.Json.Nodes;
using PiSharp.Core.Config;
using PiSharp.Core.Json;
using PiSharp.Core.Paths;
using PiSharp.Core.Session;

static void WriteOutput(string path, JsonNode? node)
{
    var dir = Path.GetDirectoryName(Path.GetFullPath(path));
    if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
    File.WriteAllText(path, PiJson.Stringify(node, indented: true), new UTF8Encoding(false));
}

if (args.Length < 3)
{
    Console.Error.WriteLine("usage: PiSharp.Probe <probe> <input.json> <output.json>");
    return 2;
}
var probe = args[0];
var inputPath = args[1];
var outputPath = args[2];
var input = PiJson.Parse(File.ReadAllText(inputPath)) as JsonObject ?? new JsonObject();
var agentDir = PiPaths.GetAgentDir();
JsonNode? result = null;
try
{
    switch (probe)
    {
        case "keybindings":
        {
            var op = PiJson.Str(input, "op") ?? "load";
            if (op == "platform-defaults")
            {
                var cases = new JsonArray();
                foreach (var item in (PiJson.Arr(input, "cases") ?? new JsonArray()).OfType<JsonObject>())
                {
                    var platform = PiJson.Str(item, "platform");
                    var env = PiJson.Obj(item, "env");
                    Func<string, string?>? getEnv = env is null ? null : name =>
                        env[name] is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;
                    var defs = PiSharp.Core.Config.Keybindings.Definitions(platform, getEnv);
                    var selected = new JsonObject();
                    foreach (var key in (PiJson.Arr(item, "keys") ?? new JsonArray()).OfType<JsonValue>().Select(v => v.TryGetValue<string>(out var s) ? s : null).Where(s => s is not null).Cast<string>())
                    {
                        selected[key] = defs.TryGetValue(key, out var def)
                            ? new JsonArray(def.DefaultKeys.Select(k => (JsonNode?)JsonValue.Create(k)).ToArray())
                            : null;
                    }
                    cases.Add(selected);
                }
                result = new JsonObject { ["cases"] = cases };
            }
            else if (op == "windows-check")
            {
                var cases = new JsonArray();
                foreach (var item in (PiJson.Arr(input, "cases") ?? new JsonArray()).OfType<JsonObject>())
                {
                    var platform = PiJson.Str(item, "platform");
                    var env = PiJson.Obj(item, "env");
                    Func<string, string?>? getEnv = env is null ? null : name =>
                        env[name] is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;
                    cases.Add(PiSharp.Core.Config.Keybindings.UseWindowsKeybindings(platform, getEnv));
                }
                result = new JsonObject { ["results"] = cases };
            }
            else
            {
                var results = new JsonArray();
                foreach (var c in (PiJson.Arr(input, "cases") ?? new JsonArray()).OfType<JsonObject>())
                {
                    var path = Path.Combine(agentDir, "keybindings.json");
                    Directory.CreateDirectory(agentDir);
                    if (c.ContainsKey("content") && c["content"] is not null)
                        File.WriteAllText(path, c["content"]!.GetValue<string>(), new UTF8Encoding(false));
                    var manager = KeybindingsManager.Create(agentDir);
                    var keys = new JsonObject();
                    foreach (var keyName in (PiJson.Arr(c, "getKeys") ?? new JsonArray()).OfType<JsonValue>().Select(v => v.TryGetValue<string>(out var s) ? s : null).Where(s => s is not null).Cast<string>())
                        keys[keyName] = new JsonArray(manager.GetKeys(keyName).Select(k => (JsonNode?)JsonValue.Create(k)).ToArray());
                    results.Add(new JsonObject
                    {
                        ["name"] = PiJson.Str(c, "name") ?? "",
                        ["loadError"] = manager.GetLoadError(),
                        ["userBindings"] = Keybindings.ConfigToJson(manager.GetUserBindings()),
                        ["keys"] = keys,
                        ["resolved"] = Keybindings.ConfigToJson(manager.GetResolvedBindings()),
                    });
                }
                result = new JsonObject { ["cases"] = results };
            }
            break;
        }
        case "session-export-jsonl":
        {
            var cwd = Environment.CurrentDirectory;
            var file = PiJson.Str(input, "file") ?? "session.jsonl";
            var sessionFile = PiPaths.ResolvePath(file, cwd);
            var manager = SessionManager.Open(sessionFile);
            var output = PiJson.Str(input, "output");
            var trailing = PiJson.Bool(input, "trailing") == true;
            Func<string?, string, IEnumerable<JsonObject>>? createTrailing = null;
            if (trailing)
            {
                createTrailing = (parentId, timestamp) =>
                [
                    new JsonObject
                    {
                        ["type"] = "custom",
                        ["customType"] = "pi.share",
                        ["id"] = "abcd1234",
                        ["parentId"] = parentId,
                        ["timestamp"] = timestamp,
                        ["data"] = new JsonObject { ["note"] = "trailing" },
                    },
                ];
            }
            var exported = SessionExportJsonl.ExportSessionToJsonl(manager, output, cwd, createTrailing);
            var text = File.ReadAllText(exported);
            var records = new JsonArray();
            foreach (var line in text.Split('\n'))
            {
                if (line.Length == 0) continue;
                records.Add(PiJson.Parse(line));
            }
            var relativePath = Path.GetRelativePath(cwd, exported).Replace('\\', '/');
            result = new JsonObject { ["path"] = relativePath, ["records"] = records, ["endsWithNewline"] = text.EndsWith('\n') };
            break;
        }
        default:
            throw new InvalidOperationException($"unknown probe: {probe}");
    }
    WriteOutput(outputPath, result);
    return 0;
}
catch (Exception ex)
{
    Console.Error.WriteLine(ex.Message);
    return 1;
}
