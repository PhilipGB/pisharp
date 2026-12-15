using System.Text.Json.Nodes;
using PiSharp.Core.Apps;
using PiSharp.Core.Json;

static class ProbeApps
{
    private static JsonObject RunTry(Func<JsonNode?> fn)
    {
        try { return new JsonObject { ["ok"] = true, ["value"] = fn() }; }
        catch (Exception ex) { return new JsonObject { ["ok"] = false, ["error"] = ex.Message }; }
    }

    private static JsonArray ArrJson(IEnumerable<string> values) => new JsonArray(values.Select(v => (JsonNode?)JsonValue.Create(v)).ToArray());
    private static JsonObject DirsJson((string Config, string Data, string State, string Cache) d) =>
        new() { ["config"] = d.Config, ["data"] = d.Data, ["state"] = d.State, ["cache"] = d.Cache };
    private static Dictionary<string, string?> EnvDict(JsonObject? o)
    {
        var d = new Dictionary<string, string?>();
        if (o is null) return d;
        foreach (var (k, v) in o)
            d[k] = v is null ? null : PiJson.Str(o, k);
        return d;
    }
    private static List<string> StringList(JsonArray? arr) => (arr ?? new JsonArray()).Select(x => x?.GetValue<string>() ?? "").ToList();

    public static JsonNode Run(JsonObject input)
    {
        var cases = new JsonArray();
        foreach (var c in (PiJson.Arr(input, "cases") ?? new JsonArray()).OfType<JsonObject>())
        {
            var name = PiJson.Str(c, "name") ?? "";
            var kind = PiJson.Str(c, "kind") ?? "";
            JsonObject result;
            if (kind == "fullPaths")
            {
                var op = PiJson.Str(c, "op") ?? "";
                result = RunTry(() => op switch
                {
                    "isFullPath" => JsonValue.Create(P4Paths.IsFullPath(PiJson.Str(c, "path") ?? "")),
                    "pathParts" => PartsJson(P4Paths.PathPartsOf(PiJson.Str(c, "path") ?? "", PiJson.Str(c, "relative") ?? "")),
                    "normalPath" => StrNode(P4Paths.NormalPath(PiJson.Str(c, "path") ?? "")),
                    "resolvedPath" => StrNode(P4Paths.ResolvedPath(PiJson.Str(c, "folder") ?? "", PiJson.Str(c, "relative") ?? "")),
                    "appendedPath" => StrNode(P4Paths.AppendedPath(PiJson.Str(c, "folder") ?? "", PiJson.Str(c, "relative") ?? "")),
                    "parentPath" => StrNode(P4Paths.ParentPath(PiJson.Str(c, "path") ?? "")),
                    "lastName" => JsonValue.Create(P4Paths.LastName(PiJson.Str(c, "path") ?? "")),
                    "pathBelow" => P4Paths.PathBelow(PiJson.Str(c, "folder") ?? "", PiJson.Str(c, "path") ?? "") is { } below ? ArrJson(below) : null,
                    "fromHome" => StrNode(P4Paths.FromHome(PiJson.Str(c, "path") ?? "", PiJson.Str(c, "home") ?? "")),
                    "pathSegments" => ArrJson(P4Paths.PathSegments(PiJson.Str(c, "path") ?? "")),
                    "segmentsPath" => StrNode(P4Paths.SegmentsPath(StringList(PiJson.Arr(c, "segments")))),
                    "fileUrlPath" => JsonValue.Create(P4Paths.FileUrlPath(PiJson.Str(c, "url") ?? "")),
                    "lastSeparator" => JsonValue.Create(P4Paths.LastSeparator(PiJson.Str(c, "text") ?? "", PiJson.Str(c, "folder") ?? "")),
                    _ => throw new InvalidOperationException("unknown fullPaths op"),
                });
            }
            else if (kind == "p4")
            {
                var op = PiJson.Str(c, "op") ?? "";
                result = RunTry(() => op switch
                {
                    "isPiName" => JsonValue.Create(AppPaths.IsPiName(PiJson.Str(c, "name"))),
                    "inOneDirectory" => DirsJson(AppPaths.InOneDirectory(PiJson.Str(c, "dir") ?? "")),
                    "serverLog" => JsonValue.Create(AppPaths.ServerLog(PiJson.Str(c, "stateDir") ?? "")),
                    "piDirsOn" => DirsJson(AppPaths.PiDirsOn(PiJson.Str(c, "platform") ?? "linux", EnvDict(PiJson.Obj(c, "env")), PiJson.Str(c, "home") ?? "", PiJson.Str(c, "name") ?? "default")),
                    "pisDirsOn" => DirsJson(AppPaths.PisDirsOn(PiJson.Str(c, "platform") ?? "linux", EnvDict(PiJson.Obj(c, "env")), PiJson.Str(c, "home") ?? "")),
                    "pipeOf" => JsonValue.Create(P4Pipe.PipeOf(PiJson.Str(c, "path") ?? "")),
                    "isNonce" => JsonValue.Create(P4Pipe.IsNonce(PiJson.Str(c, "line") ?? "")),
                    "proofOf" => JsonValue.Create(P4Pipe.ProofOf(PiJson.Str(c, "key") ?? "", PiJson.Str(c, "nonce") ?? "")),
                    "isProof" => JsonValue.Create(P4Pipe.IsProof(PiJson.Str(c, "line") ?? "", PiJson.Str(c, "key") ?? "", PiJson.Str(c, "nonce") ?? "")),
                    _ => throw new InvalidOperationException("unknown p4 op"),
                });
            }
            else if (kind == "p2")
            {
                var op = PiJson.Str(c, "op") ?? "";
                result = RunTry(() =>
                {
                    if (op == "hostDirs")
                    {
                        var dataDir = PiJson.Str(c, "dataDir") ?? "";
                        return new JsonObject
                        {
                            ["server"] = P2Apps.ServerDirectory(dataDir),
                            ["plugins"] = P2Apps.UserPluginsDirectory(dataDir),
                            ["session"] = P2Apps.SessionDirectory(dataDir, PiJson.Str(c, "id") ?? "s1"),
                            ["store"] = P2Apps.HostStore(dataDir),
                            ["files"] = P2Apps.HostFiles(dataDir),
                            ["telemetry"] = P2Apps.TelemetryStore(dataDir),
                        };
                    }
                    if (op == "serverName") return StrNode(P2Apps.NormalizeServerName(PiJson.Str(c, "input") ?? ""));
                    if (op == "stripJsonComments") return JsonValue.Create(P2Apps.StripJsonComments(PiJson.Str(c, "input") ?? ""));
                    if (op == "stripBom") return JsonValue.Create(P2Apps.StripBom(PiJson.Str(c, "input") ?? ""));
                    if (op == "location")
                    {
                        var a = PiJson.Obj(c, "a") ?? new JsonObject();
                        var b = PiJson.Obj(c, "b") ?? new JsonObject();
                        return new JsonObject
                        {
                            ["same"] = P2Apps.SameLocation(a, b),
                            ["text"] = P2Apps.LocationText(a),
                            ["shortPath"] = P2Apps.ShortPath(PiJson.Str(c, "path") ?? ""),
                            ["isRooted"] = P2Apps.IsRooted(PiJson.Str(c, "path") ?? ""),
                            ["joinPath"] = P2Apps.JoinPath(PiJson.Str(c, "base") ?? "", PiJson.Str(c, "rel") ?? ""),
                            ["parsed"] = P2Apps.ParseLocation(PiJson.Str(c, "text") ?? "", StringList(PiJson.Arr(c, "envs")), PiJson.Str(c, "fallbackEnv"), PiJson.Str(c, "fallbackCwd")),
                        };
                    }
                    if (op == "parseLocation") return P2Apps.ParseLocation(PiJson.Str(c, "text") ?? "", StringList(PiJson.Arr(c, "envs")), PiJson.Str(c, "fallbackEnv"), PiJson.Str(c, "fallbackCwd"));
                    if (op == "envDefaultModel") return P2Apps.EnvDefaultModel(EnvDict(PiJson.Obj(c, "env")));
                    if (op == "ownerOrigin") return JsonValue.Create(P2Apps.OwnerOrigin(PiJson.Str(c, "value") ?? ""));
                    if (op == "ownerLinkToken") return JsonValue.Create(P2Apps.OwnerLinkToken(PiJson.Str(c, "value") ?? "", PiJson.Str(c, "origin") ?? ""));
                    if (op == "localOwnerProof") return JsonValue.Create(P2Apps.LocalOwnerProof(PiJson.Str(c, "key") ?? "", (int)(PiJson.Long(c, "port") ?? 0), PiJson.Str(c, "challenge") ?? ""));
                    if (op == "filter")
                    {
                        HashSet<string>? modes = null;
                        if (PiJson.Arr(c, "modes") is { } ma) modes = new HashSet<string>(StringList(ma));
                        return JsonValue.Create(P2Apps.FilterTerminalOutput(PiJson.Str(c, "input") ?? "", modes));
                    }
                    if (op == "parseAllowedHosts") return ArrJson(P2Apps.ParseAllowedHosts(PiJson.Str(c, "value")));
                    if (op == "principals")
                    {
                        var request = P2Apps.Request.FromJson(PiJson.Obj(c, "request") ?? new JsonObject());
                        var allowed = StringList(PiJson.Arr(c, "allowed"));
                        var origin = P2Apps.GetRequestOrigin(request, allowed);
                        return new JsonObject
                        {
                            ["origin"] = origin is null ? null : new JsonObject { ["origin"] = origin.Origin, ["remote"] = origin.Remote, ["port"] = origin.Port },
                            ["sameOrigin"] = origin is null ? null : P2Apps.SameOrigin(request, origin),
                            ["foreign"] = P2Apps.ForeignBrowserRequest(request),
                            ["crossSiteRead"] = P2Apps.CrossSiteRead(request),
                            ["pageNavigation"] = P2Apps.PageNavigation(request),
                            ["csp"] = P2Apps.ContentSecurityPolicy(PiJson.Str(c, "nonce") ?? "", origin),
                        };
                    }
                    if (op == "csp") return P2Apps.ContentSecurityPolicy(PiJson.Str(c, "nonce") ?? "", null);
                    throw new InvalidOperationException("unknown p2 op");
                });
            }
            else result = new JsonObject { ["ok"] = false, ["error"] = "unknown kind" };
            result["name"] = name;
            cases.Add(result);
        }
        return new JsonObject { ["cases"] = cases };
    }

    private static JsonNode? StrNode(string? value) => value is null ? null : JsonValue.Create(value);
    private static JsonNode? PartsJson(P4Paths.PathParts? parts) => parts is null ? null : new JsonObject
    {
        ["system"] = parts.Windows ? "windows" : "posix",
        ["root"] = parts.Root,
        ["names"] = ArrJson(parts.Names),
    };
}
