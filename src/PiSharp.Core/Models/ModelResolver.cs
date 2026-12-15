using System.Text.RegularExpressions;

namespace PiSharp.Core.Models;

public sealed record ScopedModel(ModelInfo Model, string? ThinkingLevel);

public sealed record ModelReferenceTarget(string Provider, List<ModelInfo> ProviderModels, string ModelText, string ModelId, string? ThinkingLevel);

public abstract record ModelReferenceResult
{
    public sealed record Resolved(ModelInfo Model, string? ThinkingLevel, string? Warning = null) : ModelReferenceResult;
    public sealed record Ambiguous(List<ModelInfo> Candidates, int UsableCount, string? ThinkingLevel, string? Warning = null) : ModelReferenceResult;
    public sealed record NotFound(ModelReferenceTarget? Target = null) : ModelReferenceResult;
}

public sealed record CliModelResolution(ModelInfo? Model, string? ThinkingLevel, string? Warning, string? Error);

/// <summary>Model matching, scoping and CLI selection matching model-resolver.ts.</summary>
public static class ModelResolver
{
    public static (string Base, string Thinking)? SplitThinkingSuffix(string text)
    {
        var colon = text.LastIndexOf(':');
        if (colon < 0) return null;
        var suffix = text[(colon + 1)..];
        return ThinkingLevels.IsValid(suffix) ? (text[..colon], suffix) : null;
    }

    private static (string Provider, string ModelText)? SplitProviderPrefix(string text, IReadOnlyList<ModelInfo> models)
    {
        var lower = text.ToLowerInvariant();
        (string Provider, string ModelText)? best = null;
        foreach (var m in models)
        {
            var prefix = m.Provider.Trim().ToLowerInvariant();
            if (prefix.Length == 0 || (best is not null && best.Value.Provider.Length >= m.Provider.Length)) continue;
            if (prefix.Length >= lower.Length) continue;
            var slash = lower.IndexOf('/', prefix.Length);
            if (slash < 0 || lower[..slash].Trim() != prefix) continue;
            var modelText = text[(slash + 1)..].Trim();
            if (modelText.Length > 0) best = (m.Provider, modelText);
        }
        return best;
    }

    private static List<ModelInfo> FuzzyMatches(string text, IReadOnlyList<ModelInfo> pool)
    {
        var lower = text.ToLowerInvariant();
        return pool.Where(m => m.Id.ToLowerInvariant().Contains(lower) || (m.Name?.ToLowerInvariant().Contains(lower) ?? false)).ToList();
    }

    private static ModelInfo? BestFuzzyMatch(IReadOnlyList<ModelInfo> matches)
    {
        if (matches.Count == 0) return null;
        var lowestRank = matches.Min(m => m.Rank ?? 0);
        var ranked = matches.Where(m => (m.Rank ?? 0) == lowestRank).ToList();
        var aliases = ranked.Where(m => IsAlias(m.Id)).ToList();
        var pool = aliases.Count > 0 ? aliases : ranked;
        return pool.OrderByDescending(m => m.Id, StringComparer.Ordinal).First();
    }

    private static bool IsAlias(string id)
    {
        if (id.EndsWith("-latest", StringComparison.Ordinal)) return true;
        return !System.Text.RegularExpressions.Regex.IsMatch(id, @"-\d{8}$");
    }

    private static ModelInfo? BestFuzzy(string text, IReadOnlyList<ModelInfo> pool) => BestFuzzyMatch(FuzzyMatches(text, pool));

    private static ModelReferenceResult? SelectFuzzy(List<ModelInfo> matches, Func<string, bool> usable, string? thinkingLevel)
    {
        if (matches.Count == 0) return null;
        var multipleProviders = matches.Select(m => m.Provider).Distinct().Count() > 1;
        var usableMatches = multipleProviders ? matches.Where(m => usable(m.Provider)).ToList() : new List<ModelInfo>();
        var pool = usableMatches.Count > 0 ? usableMatches : matches;
        var best = BestFuzzyMatch(pool);
        if (best is null) return null;
        var tied = pool.Where(m => m.Id == best.Id).ToList();
        if (tied.Select(m => m.Provider).Distinct().Count() == 1)
            return new ModelReferenceResult.Resolved(best, thinkingLevel);
        return new ModelReferenceResult.Ambiguous(tied, usableMatches.Count > 0 ? tied.Count : 0, thinkingLevel);
    }

    private static ModelReferenceResult? SelectReference(string text, IReadOnlyList<ModelInfo> pool, bool fuzzy, Func<string, bool> usable, string? thinkingLevel)
    {
        var lower = text.ToLowerInvariant();
        var raw = pool.Where(m => m.Id.ToLowerInvariant() == lower).ToList();
        var split = SplitProviderPrefix(text, pool);
        ModelInfo? named = null;
        if (split is not null)
        {
            var providerModels = pool.Where(m => m.Provider == split.Value.Provider).ToList();
            var lowerModel = split.Value.ModelText.ToLowerInvariant();
            named = providerModels.FirstOrDefault(m => m.Id.ToLowerInvariant() == lowerModel)
                ?? raw.FirstOrDefault(m => m.Provider == split.Value.Provider)
                ?? (fuzzy ? BestFuzzy(split.Value.ModelText, providerModels) : null);
        }
        var others = raw.Where(m => m != named).ToList();
        var candidates = named is not null ? new List<ModelInfo> { named }.Concat(others).ToList() : others;
        if (candidates.Count == 0) return null;
        var distinctProviders = candidates.Select(m => m.Provider).Distinct().Count();
        if (distinctProviders == 1)
            return new ModelReferenceResult.Resolved(candidates[0], thinkingLevel);
        if (named is not null && usable(named.Provider))
            return new ModelReferenceResult.Resolved(named, thinkingLevel);
        var usableOthers = others.Where(m => usable(m.Provider)).ToList();
        if (usableOthers.Count == 1)
            return new ModelReferenceResult.Resolved(usableOthers[0], thinkingLevel);
        if (usableOthers.Count == 0 && named is not null)
            return new ModelReferenceResult.Resolved(named, thinkingLevel);
        return new ModelReferenceResult.Ambiguous(candidates, usableOthers.Count, thinkingLevel);
    }

    private static ModelReferenceResult ResolveText(string text, IReadOnlyList<ModelInfo> pool, bool fuzzy, Func<string, bool> usable, string thinkingSuffix, string? thinkingLevel = null)
    {
        var reference = SelectReference(text, pool, fuzzy, usable, thinkingLevel);
        if (reference is not null) return reference;
        if (fuzzy)
        {
            var fuzzyResult = SelectFuzzy(FuzzyMatches(text, pool), usable, thinkingLevel);
            if (fuzzyResult is not null) return fuzzyResult;
        }
        if (thinkingSuffix == "none") return new ModelReferenceResult.NotFound();
        var thinking = SplitThinkingSuffix(text);
        if (thinking is not null)
        {
            var inner = ResolveText(thinking.Value.Base, pool, fuzzy, usable, thinkingSuffix, thinking.Value.Thinking);
            if (inner is ModelReferenceResult.NotFound) return inner;
            return inner;
        }
        if (thinkingSuffix == "strict") return new ModelReferenceResult.NotFound();
        var colon = text.LastIndexOf(':');
        if (colon >= 0)
        {
            var suffix = text[(colon + 1)..];
            var inner = ResolveText(text[..colon], pool, fuzzy, usable, thinkingSuffix, null);
            if (inner is ModelReferenceResult.NotFound) return inner;
            return inner switch
            {
                ModelReferenceResult.Resolved r => new ModelReferenceResult.Resolved(r.Model, null, $"Invalid thinking level \"{suffix}\" in pattern \"{text}\". Using default instead."),
                ModelReferenceResult.Ambiguous a => new ModelReferenceResult.Ambiguous(a.Candidates, a.UsableCount, null, $"Invalid thinking level \"{suffix}\" in pattern \"{text}\". Using default instead."),
                _ => inner,
            };
        }
        return new ModelReferenceResult.NotFound();
    }

    public static ModelReferenceResult ResolveModelReference(string text, IEnumerable<ModelInfo> models, Func<string, bool> usable, string? provider = null, string thinkingSuffix = "strict", bool fuzzy = true)
    {
        text = text.Trim();
        if (text.Length == 0) return new ModelReferenceResult.NotFound();
        var constraint = provider?.ToLowerInvariant();
        var pool = constraint is null ? models.ToList() : models.Where(m => m.Provider.ToLowerInvariant() == constraint).ToList();
        var result = ResolveText(text, pool, fuzzy, usable, thinkingSuffix);
        if (result is not ModelReferenceResult.NotFound) return result;
        var split = SplitProviderPrefix(text, pool);
        if (constraint is not null)
        {
            if (pool.Count == 0) return result;
            var anchor = pool[0];
            return BuildTarget(anchor, pool, split?.ModelText ?? text, thinkingSuffix);
        }
        if (split is not null)
        {
            var anchor = pool.FirstOrDefault(m => m.Provider == split.Value.Provider);
            if (anchor is not null)
            {
                var providerModels = pool.Where(m => m.Provider == anchor.Provider).ToList();
                return BuildTarget(anchor, providerModels, split.Value.ModelText, thinkingSuffix);
            }
        }
        // Unknown provider with explicit provider/ prefix when provider id may be custom.
        if (split is not null)
        {
            var providerPool = pool.Where(m => m.Provider == split.Value.Provider).ToList();
            if (providerPool.Count > 0)
                return BuildTarget(providerPool[0], providerPool, split.Value.ModelText, thinkingSuffix);
        }
        return result;
    }

    private static ModelReferenceResult BuildTarget(ModelInfo anchor, List<ModelInfo> providerModels, string modelText, string thinkingSuffix)
    {
        var suffix = thinkingSuffix == "none" ? null : SplitThinkingSuffix(modelText);
        return new ModelReferenceResult.NotFound(new ModelReferenceTarget(
            anchor.Provider,
            providerModels,
            modelText,
            suffix?.Base ?? modelText,
            suffix?.Thinking));
    }

    public static (List<ScopedModel> Scoped, List<string> Diagnostics) ResolveModelScope(IEnumerable<string> patterns, IEnumerable<ModelInfo> models)
    {
        var all = models.ToList();
        var scoped = new List<ScopedModel>();
        var diagnostics = new List<string>();
        void Add(ModelInfo model, string? thinking)
        {
            if (!scoped.Any(s => s.Model.Provider == model.Provider && s.Model.Id == model.Id))
                scoped.Add(new ScopedModel(model, thinking));
        }

        foreach (var pattern in patterns)
        {
            if (pattern.Contains('*') || pattern.Contains('?') || pattern.Contains('['))
            {
                var thinking = SplitThinkingSuffix(pattern);
                var glob = thinking?.Base ?? pattern;
                var level = thinking?.Thinking;
                var exact = ResolveModelReference(glob, all, _ => true, null, "none", false);
                List<ModelInfo> matches;
                if (exact is ModelReferenceResult.Resolved resolved) matches = [resolved.Model];
                else if (exact is ModelReferenceResult.Ambiguous amb)
                {
                    matches = amb.Candidates;
                    var providers = amb.Candidates.Select(m => m.Provider).Distinct().OrderBy(x => x).ToList();
                    diagnostics.Add($"Pattern \"{pattern}\" matches several providers: {string.Join(", ", providers)}. Use provider/id to choose one.");
                }
                else
                {
                    matches = all.Where(m => GlobMatch($"{m.Provider}/{m.Id}", glob) || GlobMatch(m.Id, glob)).ToList();
                }
                if (matches.Count == 0) diagnostics.Add($"No models match pattern \"{pattern}\"");
                foreach (var m in matches) Add(m, level);
                continue;
            }
            var result = ResolveModelReference(pattern, all, _ => true, null, "lenient", true);
            if (result is ModelReferenceResult.NotFound)
            {
                diagnostics.Add($"No models match pattern \"{pattern}\"");
                continue;
            }
            if (result is ModelReferenceResult.Resolved r)
            {
                if (r.Warning is not null) diagnostics.Add(r.Warning);
                Add(r.Model, r.ThinkingLevel);
            }
            else if (result is ModelReferenceResult.Ambiguous a)
            {
                if (a.Warning is not null) diagnostics.Add(a.Warning);
                var providers = a.Candidates.Select(m => m.Provider).Distinct().OrderBy(x => x).ToList();
                diagnostics.Add($"Pattern \"{pattern}\" matches several providers: {string.Join(", ", providers)}. Use provider/id to choose one.");
                foreach (var m in a.Candidates) Add(m, a.ThinkingLevel);
            }
        }
        return (scoped, diagnostics);
    }

    private static bool GlobMatch(string text, string pattern)
    {
        var regex = "^" + Regex.Escape(pattern).Replace("\\*", ".*").Replace("\\?", ".") + "$";
        return Regex.IsMatch(text, regex, RegexOptions.IgnoreCase);
    }

    public static CliModelResolution ResolveCliModel(ModelRuntime runtime, string? cliProvider, string? cliModel, string? cliThinking, bool inlineApiKey)
    {
        if (string.IsNullOrEmpty(cliModel)) return new CliModelResolution(null, null, null, null);
        var models = runtime.GetModels();
        if (models.Count == 0) return new CliModelResolution(null, null, null, "No models available. Check your installation or add models to models.json.");
        string? provider = null;
        if (!string.IsNullOrEmpty(cliProvider))
        {
            provider = models.FirstOrDefault(m => m.Provider.ToLowerInvariant() == cliProvider.ToLowerInvariant())?.Provider;
            if (provider is null)
                return new CliModelResolution(null, null, null, $"Unknown provider \"{cliProvider}\". Use --list-models to see available providers/models.");
        }
        var result = ResolveModelReference(cliModel, models, p => !inlineApiKey && runtime.HasConfiguredAuth(p), provider, "strict", true);
        switch (result)
        {
            case ModelReferenceResult.Resolved r:
                return new CliModelResolution(r.Model, r.ThinkingLevel, r.Warning, null);
            case ModelReferenceResult.Ambiguous a:
                var matches = a.Candidates.Select(m => $"{m.Provider}/{m.Id}").OrderBy(x => x).ToList();
                var hint = inlineApiKey ? "--api-key does not choose a provider."
                    : a.UsableCount == 0 ? "No matching provider is authenticated."
                    : "More than one matching provider is authenticated.";
                return new CliModelResolution(null, null, null,
                    $"Model \"{cliModel}\" is ambiguous across providers: {string.Join(", ", matches)}. {hint} Use --provider or provider/model.");
            case ModelReferenceResult.NotFound nf:
                if (nf.Target is null)
                    return new CliModelResolution(null, null, null, $"Model \"{cliModel}\" not found. Use --list-models to see available models.");
                var target = nf.Target;
                var modelId = cliThinking is not null ? target.ModelText : target.ModelId;
                var fallbackThinking = cliThinking is not null ? null : target.ThinkingLevel;
                var baseModel = target.ProviderModels[0];
                var requestedThinking = cliThinking ?? fallbackThinking;
                var fallback = new ModelInfo
                {
                    Id = modelId, Name = modelId, Api = baseModel.Api, Provider = baseModel.Provider, BaseUrl = baseModel.BaseUrl,
                    Reasoning = baseModel.Reasoning || (!string.IsNullOrEmpty(requestedThinking) && requestedThinking != "off"),
                    ThinkingLevelMap = baseModel.ThinkingLevelMap, Input = baseModel.Input,
                    InputLimits = baseModel.InputLimits, Cost = baseModel.Cost, PromptCache = baseModel.PromptCache,
                    ContextWindow = baseModel.ContextWindow, MaxTokens = baseModel.MaxTokens, SamplingParams = baseModel.SamplingParams,
                    SamplingParamsByThinkingLevel = baseModel.SamplingParamsByThinkingLevel, Headers = baseModel.Headers, Compat = baseModel.Compat,
                };
                return new CliModelResolution(fallback, fallbackThinking, $"Model \"{modelId}\" not found for provider \"{target.Provider}\". Using custom model id.", null);
        }
        return new CliModelResolution(null, null, null, $"Model \"{cliModel}\" not found. Use --list-models to see available models.");
    }
}
