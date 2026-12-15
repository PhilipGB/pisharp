using System.Text.Json.Nodes;
using PiSharp.Core.Config;
using PiSharp.Core.Json;
using PiSharp.Core.Terminal;
using PiSharp.Core.Themes;
using PiSharp.Tui;

static class ProbeToolRenderers
{
    private static JsonArray Lines(IEnumerable<string> lines) => new(lines.Select(l => (JsonNode?)JsonValue.Create(l)).ToArray());

    private static double? Dbl(JsonObject? o, string key)
    {
        if (o is null || o[key] is not JsonValue v) return null;
        if (v.TryGetValue<double>(out var d)) return d;
        if (v.TryGetValue<int>(out var i)) return i;
        return null;
    }
    private static bool Bool(JsonObject? o, string key, bool fallback = false) =>
        o is not null && o[key] is JsonValue v && v.TryGetValue<bool>(out var b) ? b : fallback;
    private static int Int(JsonObject? o, string key, int fallback)
    {
        if (o is null || o[key] is not JsonValue v) return fallback;
        if (v.TryGetValue<int>(out var i)) return i;
        if (v.TryGetValue<double>(out var d)) return (int)d;
        return fallback;
    }

    public static JsonNode Run(JsonObject input)
    {
        TerminalImage.SetCapabilities(new TerminalCapabilities { Images = null, TrueColor = true, Hyperlinks = false });
        TuiKeybindings.Set(new KeybindingsManager(Keybindings.Definitions()));
        ThemeLibrary.InitTheme("dark", false);
        var theme = ThemeLibrary.GlobalTheme!;
        var cases = new JsonArray();
        foreach (var c in (input["cases"] as JsonArray ?? new JsonArray()).OfType<JsonObject>())
        {
            var name = PiJson.Str(c, "name") ?? "";
            var tool = PiJson.Str(c, "tool") ?? "";
            var renderer = ToolRenderers.Get(tool) ?? new GenericToolRenderer();
            var args = c["args"]?.DeepClone();
            var state = new Dictionary<string, object?>();
            var ctx = new ToolRenderContext
            {
                Args = args,
                ToolCallId = PiJson.Str(c, "toolCallId") ?? "call_1",
                State = state,
                Cwd = PiJson.Str(c, "cwd") ?? "/work",
                ExecutionStarted = Bool(c, "executionStarted"),
                ArgsComplete = Bool(c, "argsComplete"),
                IsPartial = Bool(c, "isPartial"),
                Expanded = Bool(c, "expanded"),
                ShowImages = Bool(c, "showImages"),
                IsError = false,
                DurationMs = null,
                OutputPad = Int(c, "outputPad", 0),
            };
            var width = Int(c, "width", 80);
            IReadOnlyList<string> callLines = Array.Empty<string>();
            IReadOnlyList<string> resultLines = Array.Empty<string>();
            IComponent? callComponent = null;
            callComponent = renderer.RenderCall(args, theme, ctx);
            callLines = callComponent.Render(width);
            if (c.TryGetPropertyValue("result", out var resultNode))
            {
                ctx.LastComponent = null;
                ctx.IsError = Bool(c, "resultIsError");
                ctx.IsPartial = Bool(c, "resultIsPartial", Bool(c, "isPartial"));
                ctx.DurationMs = Dbl(c, "durationMs");
                var resultComponent = renderer.RenderResult(resultNode, new ToolRenderResultOptions { Expanded = Bool(c, "expanded"), IsPartial = ctx.IsPartial }, theme, ctx);
                resultLines = resultComponent.Render(width);
            }
            cases.Add(new JsonObject { ["name"] = name, ["callLines"] = Lines(callLines), ["resultLines"] = Lines(resultLines) });
        }
        return new JsonObject { ["cases"] = cases };
    }
}
