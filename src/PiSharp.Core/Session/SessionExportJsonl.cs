using System.Text;
using System.Text.Json.Nodes;
using PiSharp.Core.Json;
using PiSharp.Core.Paths;

namespace PiSharp.Core.Session;

public static class SessionExportJsonl
{
    public static string SerializeSessionBranch(SessionManager sessionManager, Func<string?, string, IEnumerable<JsonObject>>? createTrailingEntries = null)
    {
        var timestamp = PiJson.TimestampIso();
        var header = new JsonObject
        {
            ["type"] = "session",
            ["version"] = SessionManager.CurrentSessionVersion,
            ["id"] = sessionManager.SessionId,
            ["timestamp"] = timestamp,
            ["cwd"] = sessionManager.Cwd,
        };
        var entries = new List<JsonObject> { header };
        string? parentId = null;
        foreach (var entry in sessionManager.GetBranch())
        {
            var clone = (JsonObject)entry.DeepClone();
            clone["parentId"] = parentId;
            entries.Add(clone);
            parentId = PiJson.Str(entry, "id");
        }
        if (createTrailingEntries is not null)
            entries.AddRange(createTrailingEntries(parentId, timestamp));
        return string.Join("\n", entries.Select(e => PiJson.Stringify(e))) + "\n";
    }

    public static string ExportSessionToJsonl(SessionManager sessionManager, string? outputPath = null, string? cwd = null, Func<string?, string, IEnumerable<JsonObject>>? createTrailingEntries = null)
    {
        var baseDir = cwd ?? sessionManager.Cwd;
        var defaultName = $"session-{DateTime.UtcNow:yyyy-MM-dd'T'HH-mm-ss-fff'Z'}.jsonl";
        var filePath = PiPaths.ResolvePath(outputPath ?? defaultName, baseDir);
        var dir = Path.GetDirectoryName(filePath);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        File.WriteAllText(filePath, SerializeSessionBranch(sessionManager, createTrailingEntries), new UTF8Encoding(false));
        return filePath;
    }
}
