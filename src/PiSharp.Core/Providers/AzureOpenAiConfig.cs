using PiSharp.Core.Json;
using PiSharp.Core.Models;

namespace PiSharp.Core.Providers;

public static class AzureOpenAiConfig
{
    public static string? EnvGet(LlmRequestOptions options, string name)
    {
        if (options.Env is not null && options.Env.TryGetValue(name, out var v) && !string.IsNullOrEmpty(v)) return v;
        var p = Environment.GetEnvironmentVariable(name);
        return string.IsNullOrEmpty(p) ? null : p;
    }

    public static string ResolveBaseUrl(ModelInfo model, LlmRequestOptions options)
    {
        var baseUrl = EnvGet(options, "AZURE_OPENAI_BASE_URL")?.Trim();
        if (string.IsNullOrEmpty(baseUrl))
        {
            var resource = EnvGet(options, "AZURE_OPENAI_RESOURCE_NAME");
            if (!string.IsNullOrEmpty(resource)) baseUrl = $"https://{resource}.openai.azure.com/openai/v1";
        }
        if (string.IsNullOrEmpty(baseUrl)) baseUrl = model.BaseUrl;
        if (string.IsNullOrEmpty(baseUrl))
            throw new InvalidOperationException("Azure OpenAI base URL is required. Set AZURE_OPENAI_BASE_URL or AZURE_OPENAI_RESOURCE_NAME, or pass azureBaseUrl, azureResourceName, or model.baseUrl.");
        var trimmed = baseUrl.Trim().TrimEnd('/');
        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var url)) throw new InvalidOperationException($"Invalid Azure OpenAI base URL: {baseUrl}");
        var host = url.Host;
        var isAzureHost = host.EndsWith(".openai.azure.com", StringComparison.OrdinalIgnoreCase) ||
            host.EndsWith(".cognitiveservices.azure.com", StringComparison.OrdinalIgnoreCase) ||
            host.EndsWith(".ai.azure.com", StringComparison.OrdinalIgnoreCase);
        var path = url.AbsolutePath.TrimEnd('/');
        if (isAzureHost && (path == "" || path == "/" || path == "/openai" || path == "/openai/v1/responses"))
        {
            var builder = new UriBuilder(url) { Path = "/openai/v1", Query = "" };
            return builder.Uri.ToString().TrimEnd('/');
        }
        return trimmed;
    }

    public static string ResolveDeployment(ModelInfo model, LlmRequestOptions options)
    {
        var map = EnvGet(options, "AZURE_OPENAI_DEPLOYMENT_NAME_MAP");
        if (!string.IsNullOrEmpty(map))
        {
            foreach (var entry in map.Split(','))
            {
                var trimmed = entry.Trim();
                if (trimmed.Length == 0) continue;
                var idx = trimmed.IndexOf('=');
                if (idx <= 0) continue;
                var modelId = trimmed[..idx].Trim();
                var deployment = trimmed[(idx + 1)..].Trim();
                if (modelId == model.Id && deployment.Length > 0) return deployment;
            }
        }
        return model.Id;
    }

    public static string ResolveApiVersion(LlmRequestOptions options) =>
        EnvGet(options, "AZURE_OPENAI_API_VERSION") ?? "v1";
}
