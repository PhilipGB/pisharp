using System.Diagnostics;
using System.Text.Json.Nodes;
using PiSharp.Core.Json;
using PiSharp.Core.Messages;

namespace PiSharp.Core.Tools;

public sealed class AgentToolCallOutcome
{
    public required JsonObject ToolCall { get; init; }
    public required ToolResult Result { get; init; }
    public required bool IsError { get; init; }
    public int? DurationMs { get; init; }
}

public sealed class AgentToolCallOptions
{
    public required List<ITool> Tools { get; init; }
    public required JsonObject AssistantMessage { get; init; }
    public required JsonObject Context { get; init; }
    public Func<JsonObject, Task<JsonObject?>>? BeforeToolCall { get; init; }
    public Func<JsonObject, Task<JsonObject?>>? AfterToolCall { get; init; }
    public Func<JsonObject, Task>? OnUpdate { get; init; }
    public CancellationToken Signal { get; init; }
    public ToolContext? ToolContext { get; init; }
}

public static class AgentToolRunner
{
    public static bool ShouldTerminateToolBatch(IReadOnlyList<ToolResult> results) =>
        results.Count > 0 && results.All(r => r.Terminate);

    public static (ToolResult Result, bool IsError) ApplyAfterResult(ToolResult executed, bool isError, JsonObject after)
    {
        var contentNode = after.TryGetPropertyValue("content", out var cv) && cv is not null ? cv.DeepClone() as JsonArray : null;
        var detailsNode = after.TryGetPropertyValue("details", out var dv) && dv is not null ? dv.DeepClone() : null;
        var usageNode = after.TryGetPropertyValue("usage", out var uv) && uv is JsonObject uo ? (JsonObject)uo.DeepClone() : null;
        var terminateNode = after.TryGetPropertyValue("terminate", out var tv) && tv is not null ? PiJson.Bool(after, "terminate") : null;
        var isErrNode = after.TryGetPropertyValue("isError", out var iv) && iv is not null ? PiJson.Bool(after, "isError") : null;
        JsonNode? structured;
        if (after.TryGetPropertyValue("structuredContent", out var sv))
        {
            structured = sv is null ? null : sv.DeepClone();
            if (structured is null && contentNode is null) structured = executed.StructuredContent?.DeepClone();
        }
        else structured = contentNode is not null ? null : executed.StructuredContent?.DeepClone();
        var nextError = isErrNode ?? isError;
        var next = new ToolResult
        {
            Content = contentNode ?? executed.Content,
            Details = detailsNode ?? executed.Details,
            Usage = usageNode ?? executed.Usage,
            Terminate = terminateNode ?? executed.Terminate,
            StructuredContent = structured,
            IsError = nextError,
        };
        return (next, nextError);
    }

    private static ToolResult ErrorResult(string message, bool terminate = false) => new()
    {
        Content = Transcript.TextContent(message),
        Details = new JsonObject(),
        IsError = true,
        Terminate = terminate,
    };

    private static JsonObject ResultObject(ToolResult result)
    {
        var o = new JsonObject { ["content"] = result.Content.DeepClone() };
        if (result.Details is not null) o["details"] = result.Details.DeepClone();
        if (result.Usage is not null) o["usage"] = result.Usage.DeepClone();
        if (result.Terminate) o["terminate"] = true;
        if (result.StructuredContent is not null) o["structuredContent"] = result.StructuredContent.DeepClone();
        return o;
    }

    private static JsonObject ToolCallJson(JsonObject original)
    {
        var o = new JsonObject
        {
            ["type"] = "toolCall",
            ["id"] = PiJson.Str(original, "id") ?? "",
            ["name"] = PiJson.Str(original, "name") ?? "",
            ["arguments"] = PiJson.Obj(original, "arguments")?.DeepClone() ?? new JsonObject(),
        };
        if (PiJson.Str(original, "argumentsError") is { } err) o["argumentsError"] = err;
        return o;
    }

    public static async Task<AgentToolCallOutcome> RunToolCallAsync(JsonObject toolCall, AgentToolCallOptions options)
    {
        var ct = options.Signal;
        if (ct.IsCancellationRequested)
            return new AgentToolCallOutcome { ToolCall = ToolCallJson(toolCall), Result = ErrorResult("Operation aborted"), IsError = true };
        var toolName = PiJson.Str(toolCall, "name") ?? "";
        var toolId = PiJson.Str(toolCall, "id") ?? "";
        var rawArgs = PiJson.Obj(toolCall, "arguments") ?? new JsonObject();
        var tool = options.Tools.FirstOrDefault(t => t.Name == toolName);
        if (tool is null)
            return new AgentToolCallOutcome
            {
                ToolCall = ToolCallJson(toolCall),
                Result = ErrorResult($"Tool {toolName} not found"),
                IsError = true,
            };
        JsonObject preparedArgs = rawArgs;
        try
        {
            if (tool is EditTool) preparedArgs = EditTool.PrepareArguments((JsonObject)rawArgs.DeepClone());
            else preparedArgs = await tool.PrepareArgumentsAsync((JsonObject)rawArgs.DeepClone(), ct);
            if (PiJson.Str(toolCall, "argumentsError") is { } argError)
                throw new ToolException($"Invalid arguments for tool \"{toolName}\": {argError}");
            var validated = ToolSchemaValidator.PrepareAndValidate(tool, preparedArgs, out _);
            var outcomeCall = ToolCallJson(toolCall);
            outcomeCall["arguments"] = preparedArgs.DeepClone();
            var beforeContext = new JsonObject
            {
                ["assistantMessage"] = (JsonObject)options.AssistantMessage.DeepClone(),
                ["toolCall"] = ToolCallJson(toolCall),
                ["args"] = validated.DeepClone(),
                ["context"] = (JsonObject)options.Context.DeepClone(),
            };
            if (options.BeforeToolCall is not null)
            {
                var block = await options.BeforeToolCall(beforeContext);
                if (ct.IsCancellationRequested)
                    return new AgentToolCallOutcome { ToolCall = outcomeCall, Result = ErrorResult("Operation aborted"), IsError = true };
                if (PiJson.Bool(block, "block") == true)
                {
                    var reason = PiJson.Str(block, "reason");
                    if (string.IsNullOrEmpty(reason)) reason = "Tool execution was blocked";
                    var terminate = PiJson.Bool(block, "terminate") == true;
                    var result = ErrorResult(reason, terminate);
                    if (!terminate) result = new ToolResult { Content = result.Content, Details = result.Details, IsError = true };
                    return new AgentToolCallOutcome { ToolCall = outcomeCall, Result = result, IsError = true };
                }
            }
            // Hooks may mutate the args object they were given; execute that same object without revalidation.
            var executeArgs = PiJson.Obj(beforeContext, "args") ?? validated;
            var started = Stopwatch.StartNew();
            ToolResult executed;
            bool isError;
            try
            {
                var toolCtx = options.ToolContext ?? new ToolContext { CancellationToken = ct };
                if (ct.IsCancellationRequested)
                    return new AgentToolCallOutcome { ToolCall = outcomeCall, Result = ErrorResult("Operation aborted"), IsError = true };
                executed = await tool.ExecuteAsync(toolId, executeArgs, toolCtx, async partial =>
                {
                    if (options.OnUpdate is not null) await options.OnUpdate(partial);
                }, ct);
                isError = executed.IsError;
            }
            catch (Exception ex)
            {
                executed = ErrorResult(ex.Message);
                isError = true;
            }
            var durationMs = (int)Math.Round(started.Elapsed.TotalMilliseconds);
            if (options.AfterToolCall is not null)
            {
                try
                {
                    var afterContext = new JsonObject
                    {
                        ["assistantMessage"] = (JsonObject)options.AssistantMessage.DeepClone(),
                        ["toolCall"] = ToolCallJson(toolCall),
                        ["args"] = executeArgs.DeepClone(),
                        ["result"] = ResultObject(executed),
                        ["isError"] = isError,
                        ["context"] = (JsonObject)options.Context.DeepClone(),
                    };
                    var after = await options.AfterToolCall(afterContext);
                    if (after is not null)
                    {
                        (executed, isError) = ApplyAfterResult(executed, isError, after);
                    }
                }
                catch (Exception ex)
                {
                    executed = ErrorResult(ex.Message);
                    isError = true;
                }
            }
            var finalCall = ToolCallJson(toolCall);
            finalCall["arguments"] = preparedArgs.DeepClone();
            return new AgentToolCallOutcome { ToolCall = finalCall, Result = executed, IsError = isError, DurationMs = durationMs };
        }
        catch (Exception ex)
        {
            var call = ToolCallJson(toolCall);
            call["arguments"] = preparedArgs.DeepClone();
            return new AgentToolCallOutcome { ToolCall = call, Result = ErrorResult(ex.Message), IsError = true };
        }
    }
}
