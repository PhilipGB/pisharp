using System.Text.Json.Nodes;
using PiSharp.Core.Config;
using PiSharp.Core.Json;
using PiSharp.Core.Terminal;
using PiSharp.Core.Themes;
using PiSharp.Tui;

static class ProbeInteractive
{
    private static JsonArray Lines(IEnumerable<string> lines) => new(lines.Select(l => (JsonNode?)JsonValue.Create(l)).ToArray());

    private static readonly (string Name, string Description, string? ArgumentHint)[] BuiltinSlashCommands =
    {
        ("settings", "Open settings menu", null),
        ("model", "Select model (opens selector UI)", "<provider/model>"),
        ("tree", "Navigate session tree (switch branches)", null),
        ("thinking", "Set thinking level", "<level>"),
        ("scoped-models", "Enable/disable models for Ctrl+P cycling", null),
        ("export", "Export session (HTML default, or specify path: .html/.jsonl)", null),
        ("import", "Import a JSONL session, preserving its ID and working directory", null),
        ("share", "Share session via a Radius artifact or a GitHub gist", null),
        ("bug", "Report a bug to the Pi developers", "<description>"),
        ("copy", "Copy last agent message to clipboard", null),
        ("name", "Set session display name", null),
        ("session", "Show session info and stats", null),
        ("changelog", "Show changelog entries", null),
        ("hotkeys", "Show all keyboard shortcuts", null),
        ("fork", "Create a new fork from a previous user message", null),
        ("clone", "Duplicate the current session at the current position", null),
        ("trust", "Save project trust decision for future sessions", null),
        ("login", "Configure provider authentication", "<provider>"),
        ("logout", "Remove provider authentication", null),
        ("new", "Start a new session", null),
        ("compact", "Manually compact the session context", null),
        ("resume", "Resume another session", null),
        ("reload", "Reload keybindings, extensions, skills, prompts, themes, and context files", null),
        ("quit", "Quit pi", null),
    };

    private static int? Int(JsonObject? o, string key)
    {
        if (o is null || o[key] is not JsonValue v) return null;
        if (v.TryGetValue<int>(out var i)) return i;
        if (v.TryGetValue<double>(out var d)) return (int)d;
        return null;
    }

    public static JsonNode Run(JsonObject input)
    {
        TerminalImage.SetCapabilities(new TerminalCapabilities { Images = null, TrueColor = true, Hyperlinks = false });
        TuiKeybindings.Set(new KeybindingsManager(Keybindings.Definitions()));
        ThemeLibrary.InitTheme("dark", false);
        var cases = new JsonArray();
        foreach (var c in (input["cases"] as JsonArray ?? new JsonArray()).OfType<JsonObject>())
        {
            var name = PiJson.Str(c, "name") ?? "";
            var kind = PiJson.Str(c, "kind");
            var width = Int(c, "width") ?? 60;
            JsonNode? value = null;
            switch (kind)
            {
                case "formatTokens":
                    value = new JsonArray((c["values"] as JsonArray ?? new JsonArray()).Select(v => (JsonNode?)JsonValue.Create(InteractiveText.FormatTokens(v?.GetValue<double>() ?? 0))).ToArray());
                    break;
                case "formatCwd":
                    value = JsonValue.Create(InteractiveText.FormatCwdForFooter(PiJson.Str(c, "cwd") ?? "", PiJson.Str(c, "home")));
                    break;
                case "slashCommands":
                    value = new JsonArray(BuiltinSlashCommands.Select(x =>
                    {
                        var o = new JsonObject { ["name"] = x.Name, ["description"] = x.Description };
                        if (x.ArgumentHint is not null) o["argumentHint"] = x.ArgumentHint;
                        return (JsonNode?)o;
                    }).ToArray());
                    break;
                case "keyHints":
                    value = new JsonArray((c["keys"] as JsonArray ?? new JsonArray()).Select(k =>
                    {
                        var key = k?.GetValue<string>() ?? "";
                        return (JsonNode?)new JsonObject
                        {
                            ["keyText"] = InteractiveTheme.KeyText(key),
                            ["keyDisplayText"] = InteractiveTheme.KeyDisplayText(key),
                            ["keyHint"] = InteractiveTheme.KeyHint(key, "to do"),
                        };
                    }).ToArray());
                    break;
                case "userMessage":
                    value = Lines(new UserMessageComponent(PiJson.Str(c, "text") ?? "", null, Int(c, "outputPad") ?? 1).Render(width));
                    break;
                case "assistantMessage":
                {
                    var msg = c["message"] as JsonObject ?? new JsonObject();
                    var comp = new AssistantMessageComponent(msg, c["hideThinking"]?.GetValue<bool>() == true, null, PiJson.Str(c, "hiddenThinkingLabel") ?? "Thinking...", Int(c, "outputPad") ?? 1);
                    if (c["streaming"]?.GetValue<bool>() == true) comp.UpdateContent(msg, true);
                    value = Lines(comp.Render(width));
                    break;
                }
                case "branchSummary":
                {
                    var comp = new BranchSummaryMessageComponent(PiJson.Str(c, "summary") ?? "", null, Int(c, "outputPad") ?? 1);
                    if (c["expanded"]?.GetValue<bool>() == true) comp.SetExpanded(true);
                    value = Lines(comp.Render(width));
                    break;
                }
                case "compaction":
                {
                    var comp = new CompactionSummaryMessageComponent(PiJson.Str(c, "summary") ?? "", Int(c, "tokensBefore") ?? 0, null, Int(c, "outputPad") ?? 1);
                    if (c["expanded"]?.GetValue<bool>() == true) comp.SetExpanded(true);
                    value = Lines(comp.Render(width));
                    break;
                }
                case "customMessage":
                {
                    var comp = new CustomMessageComponent(PiJson.Str(c, "customType") ?? "", PiJson.Str(c, "text") ?? "", null, Int(c, "outputPad") ?? 1);
                    value = Lines(comp.Render(width));
                    break;
                }
                case "bashExecution":
                {
                    var comp = new BashExecutionComponent(PiJson.Str(c, "command") ?? "", null, c["excludeFromContext"]?.GetValue<bool>() == true, Int(c, "outputPad") ?? 1);
                    if (c.TryGetPropertyValue("output", out var outNode) && outNode is JsonValue ov && ov.TryGetValue<string>(out var outStr)) comp.AppendOutput(outStr);
                    if (c["complete"]?.GetValue<bool>() == true)
                    {
                        int? exitCode = c["exitCode"] is JsonValue ev && ev.TryGetValue<int>(out var ec) ? ec : null;
                        comp.SetComplete(exitCode, c["cancelled"]?.GetValue<bool>() == true, PiJson.Str(c, "fullOutputPath"), PiJson.Str(c, "fullOutputError"));
                    }
                    if (c["expanded"]?.GetValue<bool>() == true) comp.SetExpanded(true);
                    value = Lines(comp.Render(width));
                    break;
                }
                case "footer":
                    value = RenderFooter(c, width);
                    break;
            }
            cases.Add(new JsonObject { ["name"] = name, ["value"] = value });
        }
        return new JsonObject { ["cases"] = cases };
    }

    private static JsonArray RenderFooter(JsonObject c, int width)
    {
        double input = 0, output = 0, cacheRead = 0, cacheWrite = 0, cost = 0;
        double? latestCacheHitRate = null;
        foreach (var e in (c["entries"] as JsonArray ?? new JsonArray()).OfType<JsonObject>())
        {
            var type = PiJson.Str(e, "type");
            JsonObject? usage = null;
            if (type == "usage") usage = e["usage"] as JsonObject;
            else if (type == "message" && e["message"] is JsonObject m && PiJson.Str(m, "role") == "assistant") usage = m["usage"] as JsonObject;
            else if ((type == "branch_summary" || type == "compaction") && e["usage"] is JsonObject u) usage = u;
            if (usage is null) continue;
            var i = PiJson.Double(usage, "input") ?? 0;
            var o = PiJson.Double(usage, "output") ?? 0;
            var cr = PiJson.Double(usage, "cacheRead") ?? 0;
            var cw = PiJson.Double(usage, "cacheWrite") ?? 0;
            var ct = PiJson.Double(usage["cost"] as JsonObject, "total") ?? 0;
            input += i; output += o; cacheRead += cr; cacheWrite += cw; cost += ct;
            if (type == "message" && e["message"] is JsonObject am && PiJson.Str(am, "role") == "assistant")
            {
                var prompt = i + cr + cw;
                latestCacheHitRate = prompt > 0 ? cr / prompt * 100 : null;
            }
        }
        var model = c["model"] as JsonObject;
        var contextUsage = new JsonObject { ["contextWindow"] = Int(c, "contextWindow") ?? 32000 };
        var percent = c.TryGetPropertyValue("contextPercent", out var pn) && pn is JsonValue pv && pv.TryGetValue<double>(out var pd) ? pd : (double?)null;
        var statuses = new Dictionary<string, string>();
        if (c["statuses"] is JsonObject so) foreach (var kv in so) if (kv.Value is JsonValue sv && sv.TryGetValue<string>(out var st)) statuses[kv.Key] = st;
        var modelId = model is not null ? PiJson.Str(model, "id") ?? "" : "";
        var stats = new FooterStats
        {
            ModelId = modelId,
            ModelReasoning = model is not null && PiJson.Bool(model, "reasoning") == true,
            ThinkingLevel = PiJson.Str(c, "thinkingLevel") ?? "off",
            Cwd = PiJson.Str(c, "cwd") ?? "/home/u/proj",
            Home = Environment.GetEnvironmentVariable("HOME"),
            Branch = PiJson.Str(c, "branch"),
            SessionName = PiJson.Str(c, "sessionName"),
            Input = input, Output = output, CacheRead = cacheRead, CacheWrite = cacheWrite, Cost = cost,
            LatestCacheHitRate = latestCacheHitRate,
            ContextWindow = Int(c, "contextWindow") ?? 32000,
            ContextPercent = percent,
            ContextPercentValue = percent ?? 0,
            AutoCompactEnabled = c["autoCompact"]?.GetValue<bool>() != false,
            AvailableProviderCount = Int(c, "availableProviderCount") ?? 1,
            Provider = model is not null ? PiJson.Str(model, "provider") : null,
            ExtensionStatuses = statuses,
        };
        return Lines(InteractiveFooter.Render(width, stats));
    }
}
