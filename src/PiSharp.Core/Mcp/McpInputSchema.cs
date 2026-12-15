using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace PiSharp.Core.Mcp;

/// <summary>Input schema checks shared with MCP tool declarations.</summary>
public static class McpInputSchema
{
    private static readonly Regex PropertyName = new("^[a-zA-Z0-9_.-]{1,64}$", RegexOptions.Compiled | RegexOptions.CultureInvariant);

    /// <summary>Whether every property name in an MCP input schema is accepted by model provider APIs.</summary>
    public static bool IsDeclarable(JsonNode? schema)
    {
        if (schema is JsonArray array) return array.All(IsDeclarable);
        if (schema is not JsonObject obj) return true;
        foreach (var (key, value) in obj)
        {
            if (key == "properties" && value is JsonObject properties)
            {
                foreach (var (name, property) in properties)
                    if (!PropertyName.IsMatch(name) || !IsDeclarable(property)) return false;
            }
            else if (key is not ("const" or "enum" or "default" or "examples") && !IsDeclarable(value))
            {
                return false;
            }
        }
        return true;
    }
}
