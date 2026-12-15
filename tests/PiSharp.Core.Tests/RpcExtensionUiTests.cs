using System.Text.Json.Nodes;
using PiSharp.Core.Extensions;
using Xunit;

namespace PiSharp.Core.Tests;

public sealed class RpcExtensionUiTests
{
    [Fact]
    public async Task DialogRequestsResolveMatchingResponses()
    {
        var requests = new List<JsonObject>();
        var ui = new RpcExtensionUiContext(request => requests.Add((JsonObject)request.DeepClone()));
        var selectTask = ui.SelectAsync("Pick", ["A", "B"], new ExtensionUiDialogOptions { TimeoutMs = 1000 });
        var request = Assert.Single(requests);
        Assert.Equal("extension_ui_request", request["type"]!.GetValue<string>());
        Assert.Equal("select", request["method"]!.GetValue<string>());
        Assert.Equal(1000d, request["timeout"]!.GetValue<double>());
        ui.HandleResponse(new JsonObject
        {
            ["type"] = "extension_ui_response",
            ["id"] = request["id"]!.GetValue<string>(),
            ["value"] = "B",
        });
        Assert.Equal("B", await selectTask);

        var confirmTask = ui.ConfirmAsync("Sure?", "Message");
        var confirmRequest = requests[^1];
        ui.HandleResponse(new JsonObject
        {
            ["type"] = "extension_ui_response",
            ["id"] = confirmRequest["id"]!.GetValue<string>(),
            ["cancelled"] = true,
        });
        Assert.False(await confirmTask);
    }

    [Fact]
    public async Task TimeoutCancellationAndUnknownIdsUseDefaults()
    {
        var requests = new List<JsonObject>();
        var ui = new RpcExtensionUiContext(request => requests.Add((JsonObject)request.DeepClone()));
        ui.HandleResponse(new JsonObject { ["type"] = "extension_ui_response", ["id"] = "unknown", ["value"] = "ignored" });
        Assert.Empty(requests);

        var timedOut = await ui.InputAsync("Value", "placeholder", new ExtensionUiDialogOptions { TimeoutMs = 10 });
        Assert.Null(timedOut);
        Assert.Equal(10d, requests[^1]["timeout"]!.GetValue<double>());

        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var preaborted = await ui.ConfirmAsync("Aborted", "Message", new ExtensionUiDialogOptions { Cancellation = cts.Token });
        Assert.False(preaborted);
        Assert.Single(requests);
    }

    [Fact]
    public async Task FireAndForgetAndLimitationsMatchRpcMode()
    {
        var requests = new List<JsonObject>();
        var ui = new RpcExtensionUiContext(request => requests.Add((JsonObject)request.DeepClone()));
        ui.Notify("hello");
        ui.SetStatus("key", null);
        ui.SetWidget("widget", null);
        ui.SetWidget("widget", new[] { "a", "b" }, new ExtensionWidgetOptions { Placement = "belowEditor" });
        ui.SetWidget("widget", new object());
        ui.PasteToEditor("text");
        Assert.Equal(5, requests.Count);
        Assert.Equal(new[] { "notify", "setStatus", "setWidget", "setWidget", "set_editor_text" }, requests.Select(r => r["method"]!.GetValue<string>()).ToArray());
        Assert.Null(requests[1]["statusText"]);
        Assert.Null(requests[2]["widgetLines"]);
        Assert.Equal("belowEditor", requests[3]["widgetPlacement"]!.GetValue<string>());
        Assert.Equal("text", requests[4]["text"]!.GetValue<string>());

        await ui.CustomAsync();
        Assert.True(ui.OnTerminalInput(_ => { }) is not null);
        Assert.Equal("", ui.GetEditorText());
        Assert.Null(ui.GetEditorComponent());
        Assert.Empty(ui.GetAllThemes());
        Assert.Null(ui.GetTheme("dark"));
        var theme = ui.SetTheme("dark");
        Assert.False(theme.Success);
        Assert.Equal("Theme switching not supported in RPC mode", theme.Error);
        Assert.False(ui.GetToolsExpanded());
    }
}
