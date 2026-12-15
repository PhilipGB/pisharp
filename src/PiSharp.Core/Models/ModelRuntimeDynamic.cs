using System.Text.Json.Nodes;
using PiSharp.Core.Config;
using PiSharp.Core.Json;

namespace PiSharp.Core.Models;

public sealed partial class ModelRuntime
{
    private readonly HashSet<string> _dynamicProviders = new(StringComparer.Ordinal);

    public void RegisterDynamicProvider(string name, JsonObject config)
    {
        if (string.IsNullOrWhiteSpace(name)) throw new InvalidOperationException("Provider name is required");
        var baseUrl = PiJson.Str(config, "baseUrl");
        var api = PiJson.Str(config, "api");
        var models = PiJson.Arr(config, "models");
        var headers = PiJson.Obj(config, "headers");
        var headerMap = new Dictionary<string, string>(StringComparer.Ordinal);
        if (headers is not null)
            foreach (var kv in headers)
                if (kv.Value is JsonValue hv && hv.TryGetValue<string>(out var hs)) headerMap[kv.Key] = hs;
        var modelsJson = new List<JsonObject>();
        if (models is not null)
            foreach (var m in models.OfType<JsonObject>()) modelsJson.Add((JsonObject)m.DeepClone());
        if (modelsJson.Count > 0)
        {
            var existing = _models.Where(m => m.Provider == name).ToList();
            foreach (var old in existing) _models.Remove(old);
            foreach (var modelJson in modelsJson)
            {
                if (string.IsNullOrEmpty(PiJson.Str(modelJson, "id"))) continue;
                if (api is not null && PiJson.Str(modelJson, "api") is null) modelJson["api"] = api;
                if (baseUrl is not null && PiJson.Str(modelJson, "baseUrl") is null) modelJson["baseUrl"] = baseUrl;
                ModelInfo model;
                try
                {
                    model = ModelInfo.FromProviderModelJson(name, modelJson, baseUrl, api, PiJson.Obj(config, "compat"), headers);
                }
                catch
                {
                    continue;
                }
                if (string.IsNullOrEmpty(model.Api) || string.IsNullOrEmpty(model.BaseUrl)) continue;
                _models.Add(model);
            }
        }
        else if (!string.IsNullOrEmpty(baseUrl))
        {
            for (var i = 0; i < _models.Count; i++)
            {
                var m = _models[i];
                if (m.Provider != name) continue;
                _models[i] = new ModelInfo
                {
                    Id = m.Id, Name = m.Name, Api = m.Api, Provider = m.Provider, BaseUrl = baseUrl!,
                    Type = m.Type, Output = m.Output, Reasoning = m.Reasoning, ThinkingLevelMap = m.ThinkingLevelMap,
                    Input = m.Input, InputLimits = m.InputLimits, Cost = m.Cost, PromptCache = m.PromptCache,
                    ContextWindow = m.ContextWindow, MaxTokens = m.MaxTokens, SamplingParams = m.SamplingParams,
                    SamplingParamsByThinkingLevel = m.SamplingParamsByThinkingLevel,
                    Headers = headerMap.Count > 0 ? headerMap : m.Headers, Compat = m.Compat,
                    Rank = m.Rank, Label = m.Label, Extra = m.Extra, RawJson = m.RawJson,
                };
            }
        }
        var apiKey = PiJson.Str(config, "apiKey");
        if (!string.IsNullOrEmpty(apiKey))
        {
            var resolved = ConfigValue.Resolve(apiKey);
            _configured[name] = new AuthResult
            {
                ApiKey = string.IsNullOrEmpty(resolved) ? apiKey : resolved,
                Headers = headerMap.Count > 0 ? headerMap : null,
                Source = "extension",
                Type = "api_key",
            };
        }
        else if (headerMap.Count > 0)
        {
            _configured[name] = new AuthResult
            {
                ApiKey = "",
                Headers = headerMap,
                Source = "extension",
                Type = "api_key",
            };
        }
        _dynamicProviders.Add(name);
    }

    public void UnregisterDynamicProvider(string name)
    {
        if (!_dynamicProviders.Contains(name)) return;
        _dynamicProviders.Remove(name);
        _models.RemoveAll(m => m.Provider == name);
        _configured.Remove(name);
        _runtimeKeys.Remove(name);
    }
}
