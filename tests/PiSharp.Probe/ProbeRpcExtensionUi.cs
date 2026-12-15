using System.Text.Json.Nodes;
using PiSharp.Core.Extensions;
using PiSharp.Core.Json;

static class ProbeRpcExtensionUi
{
    private static JsonObject UndefinedMarker() => new() { ["__undef"] = true };

    private static JsonNode? EncodeResult(object? value) => value switch
    {
        null => UndefinedMarker(),
        bool b => JsonValue.Create(b),
        string s => JsonValue.Create(s),
        int i => JsonValue.Create(i),
        double d => JsonValue.Create(d),
        JsonNode node => node.DeepClone(),
        IReadOnlyList<ExtensionThemeInfo> themes => new JsonArray(themes.Select(t => (JsonNode?)new JsonObject
        {
            ["name"] = t.Name,
            ["path"] = t.Path,
        }).ToArray()),
        _ => JsonValue.Create(Convert.ToString(value, System.Globalization.CultureInfo.InvariantCulture)),
    };

    private static bool? BoolArg(JsonArray args, int index)
    {
        if (index >= args.Count || args[index] is not JsonValue value) return null;
        return value.TryGetValue<bool>(out var b) ? b : null;
    }

    private static string? StringArg(JsonArray args, int index)
    {
        if (index >= args.Count) return null;
        return args[index] is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;
    }

    private static JsonArray StringListArg(JsonArray args, int index)
    {
        if (index >= args.Count || args[index] is not JsonArray array) return new JsonArray();
        var result = new JsonArray();
        foreach (var item in array)
            if (item is JsonValue value && value.TryGetValue<string>(out var text))
                result.Add(JsonValue.Create(text));
        return result;
    }

    private static List<string> StringLinesArg(JsonArray args, int index)
    {
        var result = new List<string>();
        if (index >= args.Count || args[index] is not JsonArray array) return result;
        foreach (var item in array)
            if (item is JsonValue value && value.TryGetValue<string>(out var text))
                result.Add(text);
        return result;
    }

    private static ExtensionUiDialogOptions? DialogOptions(JsonObject step, out CancellationTokenSource? cts)
    {
        cts = null;
        double? timeout = PiJson.Double(step, "timeout");
        CancellationToken token = default;
        if (PiJson.Bool(step, "abortBefore") == true)
        {
            cts = new CancellationTokenSource();
            cts.Cancel();
            token = cts.Token;
        }
        else if (PiJson.Double(step, "abortAfterMs") is { } abortAfter)
        {
            cts = new CancellationTokenSource();
            token = cts.Token;
            var source = cts;
            _ = Task.Run(async () =>
            {
                await Task.Delay(Math.Max(0, (int)Math.Ceiling(abortAfter)));
                try { source.Cancel(); } catch (ObjectDisposedException) { }
            });
        }
        if (timeout is null && !token.CanBeCanceled) return null;
        return new ExtensionUiDialogOptions { TimeoutMs = timeout, Cancellation = token };
    }

    public static async Task<JsonNode> RunAsync(JsonObject input)
    {
        var cases = new JsonArray();
        foreach (var caseNode in PiJson.Arr(input, "cases") ?? new JsonArray())
        {
            var c = caseNode as JsonObject ?? new JsonObject();
            var steps = PiJson.Arr(c, "steps") ?? new JsonArray();
            var requests = new JsonArray();
            var log = new JsonArray();
            var requestCount = 0;
            string? lastActualId = null;
            var ui = new RpcExtensionUiContext(request =>
            {
                lastActualId = PiJson.Str(request, "id");
                var copy = (JsonObject)request.DeepClone();
                copy["id"] = $"req-{++requestCount}";
                requests.Add(copy);
            });
            void AddLog(string method, object? result) => log.Add(new JsonObject
            {
                ["method"] = method,
                ["result"] = EncodeResult(result),
            });
            foreach (var stepNode in steps)
            {
                var step = stepNode as JsonObject ?? new JsonObject();
                var method = PiJson.Str(step, "method") ?? "";
                var args = PiJson.Arr(step, "args") ?? new JsonArray();
                try
                {
                    switch (method)
                    {
                        case "select":
                        {
                            var options = StringListArg(args, 1).Select(n => n!.GetValue<string>()).ToList();
                            var opts = DialogOptions(step, out var cts);
                            lastActualId = null;
                            var task = ui.SelectAsync(StringArg(args, 0) ?? "", options, opts);
                            SendResponseIfPresent(step, ui, lastActualId);
                            var result = await task;
                            cts?.Dispose();
                            AddLog(method, result is null ? null : (object)result);
                            break;
                        }
                        case "confirm":
                        {
                            var opts = DialogOptions(step, out var cts);
                            lastActualId = null;
                            var task = ui.ConfirmAsync(StringArg(args, 0) ?? "", StringArg(args, 1) ?? "", opts);
                            SendResponseIfPresent(step, ui, lastActualId);
                            var result = await task;
                            cts?.Dispose();
                            AddLog(method, result);
                            break;
                        }
                        case "input":
                        {
                            var opts = DialogOptions(step, out var cts);
                            lastActualId = null;
                            var task = ui.InputAsync(StringArg(args, 0) ?? "", StringArg(args, 1), opts);
                            SendResponseIfPresent(step, ui, lastActualId);
                            var result = await task;
                            cts?.Dispose();
                            AddLog(method, result is null ? null : (object)result);
                            break;
                        }
                        case "editor":
                        {
                            lastActualId = null;
                            var task = ui.EditorAsync(StringArg(args, 0) ?? "", StringArg(args, 1));
                            SendResponseIfPresent(step, ui, lastActualId);
                            var result = await task;
                            AddLog(method, result is null ? null : (object)result);
                            break;
                        }
                        case "notify":
                            ui.Notify(StringArg(args, 0) ?? "", StringArg(args, 1));
                            AddLog(method, null);
                            break;
                        case "onTerminalInput":
                        {
                            var unsubscribe = ui.OnTerminalInput(_ => { });
                            unsubscribe();
                            AddLog(method, "function");
                            break;
                        }
                        case "setStatus":
                            ui.SetStatus(StringArg(args, 0) ?? "", StringArg(args, 1));
                            AddLog(method, null);
                            break;
                        case "setWorkingMessage":
                            ui.SetWorkingMessage(StringArg(args, 0));
                            AddLog(method, null);
                            break;
                        case "setWorkingVisible":
                            ui.SetWorkingVisible(BoolArg(args, 0) ?? (PiJson.Bool(step, "visible") == true));
                            AddLog(method, null);
                            break;
                        case "setWorkingIndicator":
                            ui.SetWorkingIndicator(null);
                            AddLog(method, null);
                            break;
                        case "setHiddenThinkingLabel":
                            ui.SetHiddenThinkingLabel(StringArg(args, 0));
                            AddLog(method, null);
                            break;
                        case "setWidget":
                        {
                            object? content;
                            if (PiJson.Bool(step, "factory") == true) content = new object();
                            else if (args.Count <= 1) content = null;
                            else if (args[1] is JsonArray) content = StringLinesArg(args, 1);
                            else if (args[1] is JsonValue v && v.TryGetValue<string>(out var text)) content = text;
                            else content = null;
                            var widgetOptions = new ExtensionWidgetOptions
                            {
                                Placement = args.Count > 2 && args[2] is JsonObject placementObj ? PiJson.Str(placementObj, "placement") : null,
                            };
                            ui.SetWidget(StringArg(args, 0) ?? "", content, widgetOptions);
                            AddLog(method, null);
                            break;
                        }
                        case "setFooter":
                            ui.SetFooter(null);
                            AddLog(method, null);
                            break;
                        case "setHeader":
                            ui.SetHeader(null);
                            AddLog(method, null);
                            break;
                        case "setTitle":
                            ui.SetTitle(StringArg(args, 0) ?? "");
                            AddLog(method, null);
                            break;
                        case "custom":
                            await ui.CustomAsync();
                            AddLog(method, null);
                            break;
                        case "pasteToEditor":
                            ui.PasteToEditor(StringArg(args, 0) ?? "");
                            AddLog(method, null);
                            break;
                        case "setEditorText":
                            ui.SetEditorText(StringArg(args, 0) ?? "");
                            AddLog(method, null);
                            break;
                        case "getEditorText":
                            AddLog(method, ui.GetEditorText());
                            break;
                        case "addAutocompleteProvider":
                            ui.AddAutocompleteProvider(null);
                            AddLog(method, null);
                            break;
                        case "setEditorComponent":
                            ui.SetEditorComponent(PiJson.Bool(step, "factory") == true ? new object() : null);
                            AddLog(method, null);
                            break;
                        case "getEditorComponent":
                            AddLog(method, ui.GetEditorComponent());
                            break;
                        case "getAllThemes":
                            AddLog(method, ui.GetAllThemes());
                            break;
                        case "getTheme":
                            AddLog(method, ui.GetTheme(StringArg(args, 0) ?? ""));
                            break;
                        case "setTheme":
                        {
                            var result = ui.SetTheme(StringArg(args, 0) ?? "");
                            var node = new JsonObject { ["success"] = result.Success };
                            if (result.Error is not null) node["error"] = result.Error;
                            AddLog(method, node);
                            break;
                        }
                        case "getToolsExpanded":
                            AddLog(method, ui.GetToolsExpanded());
                            break;
                        case "setToolsExpanded":
                            ui.SetToolsExpanded(BoolArg(args, 0) ?? (PiJson.Bool(step, "expanded") == true));
                            AddLog(method, null);
                            break;
                        default:
                            log.Add(new JsonObject { ["method"] = method, ["error"] = "unknown method" });
                            break;
                    }
                }
                catch (Exception ex)
                {
                    log.Add(new JsonObject { ["method"] = method, ["error"] = ex.Message });
                }
            }
            cases.Add(new JsonObject
            {
                ["name"] = PiJson.Str(c, "name") ?? "",
                ["requests"] = requests,
                ["log"] = log,
            });
        }
        return new JsonObject { ["cases"] = cases };
    }

    private static void SendResponseIfPresent(JsonObject step, RpcExtensionUiContext ui, string? requestId)
    {
        if (PiJson.Obj(step, "response") is not { } responseSpec) return;
        if (requestId is null) return;
        var response = new JsonObject
        {
            ["type"] = "extension_ui_response",
            ["id"] = requestId,
        };
        foreach (var (key, value) in responseSpec) response[key] = value?.DeepClone();
        ui.HandleResponse(response);
    }
}
