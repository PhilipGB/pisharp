using System.Text.Json.Nodes;
using PiSharp.Core.Json;

namespace PiSharp.Core.Tools;

public sealed class PowerShellTool : ITool
{
    public string Name => "powershell";
    public JsonObject Declaration => ToolSchemas.PowerShell;
    public string? PromptSnippet => "Execute PowerShell commands";
    public IReadOnlyList<string> PromptGuidelines => ["You can inspect PI_* environment variables for current model and session details."];
    public async Task<ToolResult> ExecuteAsync(string toolCallId, JsonObject args, ToolContext ctx, Func<JsonObject, Task>? onUpdate, CancellationToken ct)
    {
        var command = PiJson.Str(args, "command")!;
        var timeout = PiJson.Double(args, "timeout");
        return await ShellTool.RunAsync("powershell", "PowerShell", "pi-powershell", command, timeout, ctx, onUpdate, ct);
    }
}
