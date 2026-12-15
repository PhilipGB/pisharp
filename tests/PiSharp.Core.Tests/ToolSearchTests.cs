using System.Text.Json.Nodes;
using PiSharp.Core.Tools;
using Xunit;

namespace PiSharp.Core.Tests;

public sealed class ToolSearchTests
{
    [Fact]
    public void TokenizeSegmentsUnicodeAndStemsAscii()
    {
        Assert.Equal(new[] { "list", "issue", "git", "hub", "repo" }, ToolSearchRanking.Tokenize("listIssues for the GitHub_repo"));
        Assert.Equal(new[] { "搜索", "仓库", "问题" }, ToolSearchRanking.Tokenize("搜索仓库问题"));
        Assert.Equal(new[] { "文書", "を", "検索" }, ToolSearchRanking.Tokenize("文書を検索"));
        Assert.Equal(new[] { "ค้นหา", "เอกสาร" }, ToolSearchRanking.Tokenize("ค้นหาเอกสาร"));
    }

    [Fact]
    public async Task ToolSearchLoadsSearchableDeferredTools()
    {
        var tools = new[]
        {
            new ToolSearchToolInfo
            {
                Name = "mcp__docs__search",
                Description = "Search the docs.",
                Parameters = new JsonObject { ["type"] = "object", ["properties"] = new JsonObject { ["q"] = new JsonObject { ["type"] = "string" } } },
                Exposure = "deferred",
                Namespace = new ToolSearchNamespace { Name = "mcp__docs", Description = "Docs" },
            },
            new ToolSearchToolInfo
            {
                Name = "mcp__docs__direct",
                Description = "Search direct docs.",
                Exposure = "direct",
            },
        };
        var environment = new InMemoryToolSearchEnvironment(tools, ["tool_search"]);
        var tool = new ToolSearchTool(environment);
        var result = await tool.ExecuteAsync("call-1", new JsonObject { ["query"] = "search docs", ["limit"] = 1d },
            new ToolContext(), null, CancellationToken.None);
        Assert.Equal(["tool_search", "mcp__docs__search"], environment.GetActiveTools());
        var content = (JsonArray)result.Content;
        var text = content[0]!["text"]!.GetValue<string>();
        Assert.Equal("Loaded 1 tool. They are available from your next call:\n- mcp__docs__search: Search the docs.", text);
        Assert.Equal(["mcp__docs__search"], ((JsonArray)result.Details!["loaded"]!).Select(n => n!.GetValue<string>()).ToArray());
    }
}
