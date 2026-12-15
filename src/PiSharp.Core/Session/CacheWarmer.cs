using System.Text.Json.Nodes;
using PiSharp.Core.Config;
using PiSharp.Core.Json;
using PiSharp.Core.Messages;
using PiSharp.Core.Models;
using PiSharp.Core.Providers;

namespace PiSharp.Core.Session;

public sealed class CacheWarmDecision
{
    public required string Phase { get; init; }
    public double WarmCost { get; init; }
    public double MissCost { get; init; }
    public double ContinuationProbability { get; init; }
    public double ExpectedSavings { get; init; }
    public bool EconomicsAvailable { get; init; }
    public required string Action { get; init; }

    public JsonObject ToJson() => new()
    {
        ["phase"] = Phase,
        ["warmCost"] = WarmCost,
        ["missCost"] = MissCost,
        ["continuationProbability"] = ContinuationProbability,
        ["expectedSavings"] = ExpectedSavings,
        ["economicsAvailable"] = EconomicsAvailable,
        ["action"] = Action,
    };
}

public static class CacheWarmingPolicy
{
    public const double MaxAgeMs = 60 * 60_000;
    public const double MaxIdleAgeMs = 30 * 60_000;
    public const double MinimumExpectedSavings = 0.05;
    public const double IdleContinuationProbability = 0.15;

    public static double? GetDelayMs(double ttlMs)
    {
        if (ttlMs <= 10_000) return null;
        return Math.Max(1, Math.Floor(Math.Min(ttlMs * 0.9, ttlMs - 10_000)));
    }

    public static double? GetPromptCacheTtlMs(ModelInfo model, LlmRequestOptions? options)
    {
        var retention = options?.CacheRetention;
        if (string.IsNullOrEmpty(retention))
        {
            var envLong = options?.Env?.TryGetValue("PI_CACHE_RETENTION", out var envVal) == true && envVal == "long";
            retention = envLong ? "long" : "short";
        }
        if (retention == "none") return null;
        if (model.PromptCache is null) return null;
        var seconds = PiJson.Double(model.PromptCache, retention);
        return seconds is null ? null : seconds.Value * 1000;
    }

    public static bool IsReplayable(ModelInfo model, LlmRequestOptions? options)
    {
        var reasoning = options?.Reasoning;
        if (string.IsNullOrEmpty(reasoning) || reasoning == "off") return true;
        if (model.Api != "anthropic-messages") return true;
        return PiJson.Bool(model.Compat, "forceAdaptiveThinking") == true;
    }

    public static CacheWarmDecision Evaluate(ModelInfo model, long promptTokens, string phase)
    {
        var cacheHitCost = Price(model, new JsonObject { ["cacheRead"] = promptTokens });
        var cacheMissCost = Price(model, model.Cost.CacheWrite > 0
            ? new JsonObject { ["cacheWrite"] = promptTokens }
            : new JsonObject { ["input"] = promptTokens });
        var warmCost = Price(model, new JsonObject { ["cacheRead"] = promptTokens, ["output"] = 1 });
        var missCost = Math.Max(0, cacheMissCost - cacheHitCost);
        var probability = phase == "idle" ? IdleContinuationProbability : 1.0;
        var economicsAvailable = promptTokens > 0 && (cacheHitCost > 0 || cacheMissCost > 0);
        var expectedSavings = probability * missCost - warmCost;
        return new CacheWarmDecision
        {
            Phase = phase,
            WarmCost = warmCost,
            MissCost = missCost,
            ContinuationProbability = probability,
            ExpectedSavings = expectedSavings,
            EconomicsAvailable = economicsAvailable,
            Action = expectedSavings >= MinimumExpectedSavings ? "warm" : "stop",
        };
    }

    private static double Price(ModelInfo model, JsonObject partial)
    {
        var usage = Transcript.CreateEmptyUsage();
        foreach (var (key, value) in partial) usage[key] = value?.DeepClone();
        Transcript.CalculateCost(model, usage);
        return PiJson.Double(PiJson.Obj(usage, "cost"), "total") ?? 0;
    }
}

public sealed class CacheWarmer : IDisposable
{
    private sealed class ActiveRun
    {
        public required ModelInfo Model { get; init; }
        public required List<JsonObject> Context { get; init; }
        public required LlmRequestOptions Options { get; init; }
        public required Func<bool> IsCurrent { get; init; }
        public double TtlMs { get; init; }
        public double DelayMs { get; init; }
        public long StartedAt { get; init; }
        public long NextWarmAt { get; set; }
        public long RefreshDeadlineAt { get; set; }
        public string Phase { get; set; } = "streaming";
        public bool ExtensionOverride { get; set; }
        public CancellationTokenSource Controller { get; init; } = new();
        public long TimerGeneration { get; set; }
    }

    private readonly Func<string> _getMode;
    private readonly Func<List<JsonObject>> _getBranch;
    private readonly Func<string, string, string, JsonObject, string?, JsonObject> _appendUsage;
    private readonly object _lock = new();
    private ActiveRun? _run;
    private string _inactiveReason = "waiting for first request";
    private JsonObject? _inactiveDecision;
    private bool _inactiveOverride;
    private bool _disposed;

    public Action<JsonObject>? OnWarmed { get; set; }

    public CacheWarmer(
        Func<string> getMode,
        Func<List<JsonObject>> getBranch,
        Func<string, string, string, JsonObject, string?, JsonObject> appendUsage)
    {
        _getMode = getMode;
        _getBranch = getBranch;
        _appendUsage = appendUsage;
    }

    public JsonObject? Status()
    {
        lock (_lock)
        {
            var mode = _getMode();
            if (mode == "off") return new JsonObject { ["state"] = "inactive", ["reason"] = "cache warming disabled" };
            if (_run is null)
            {
                var o = new JsonObject { ["state"] = "inactive", ["reason"] = _inactiveReason };
                if (_inactiveDecision is not null) o["decision"] = _inactiveDecision.DeepClone();
                if (_inactiveOverride) o["extensionOverride"] = true;
                return o;
            }
            if (!_run.IsCurrent()) return new JsonObject { ["state"] = "inactive", ["reason"] = "conversation context changed" };
            var decision = Evaluate(_run);
            var refreshing = _run.TimerGeneration == 0;
            if (!decision.EconomicsAvailable && !refreshing)
                return new JsonObject { ["state"] = "inactive", ["reason"] = "cache economics unavailable" };
            return new JsonObject
            {
                ["state"] = refreshing ? "refreshing" : "scheduled",
                ["nextWarmAt"] = _run.NextWarmAt,
                ["decision"] = decision.ToJson(),
                ["extensionOverride"] = _run.ExtensionOverride,
            };
        }
    }

    public void Start(ModelInfo model, List<JsonObject> context, LlmRequestOptions options, Func<bool> isCurrent)
    {
        lock (_lock)
        {
            if (_disposed) return;
            ClearRunLocked();
            var mode = _getMode();
            if (mode == "off") { StopLocked("cache warming disabled"); return; }
            if (!CacheWarmingPolicy.IsReplayable(model, options)) { StopLocked("request cannot be replayed safely"); return; }
            var ttlMs = CacheWarmingPolicy.GetPromptCacheTtlMs(model, options);
            if (ttlMs is null)
            {
                StopLocked(options.CacheRetention == "none" ? "request disabled prompt caching" : "cache lifetime unavailable");
                return;
            }
            var delayMs = CacheWarmingPolicy.GetDelayMs(ttlMs.Value);
            if (delayMs is null) { StopLocked("cache lifetime unavailable"); return; }
            var snapshot = context.Select(m => (JsonObject)m.DeepClone()).ToList();
            var run = new ActiveRun
            {
                Model = model,
                Context = snapshot,
                Options = options,
                IsCurrent = isCurrent,
                TtlMs = ttlMs.Value,
                DelayMs = delayMs.Value,
                StartedAt = NowMs(),
            };
            _run = run;
            ScheduleLocked(run);
        }
    }

    public void OnAgentSettled()
    {
        lock (_lock)
        {
            var run = _run;
            if (run is null) return;
            if (_getMode() == "streaming") { StopLocked("agent run settled"); return; }
            run.Phase = "idle";
            var deadline = run.StartedAt + (long)CacheWarmingPolicy.MaxIdleAgeMs;
            if (run.NextWarmAt > deadline || NowMs() >= deadline)
            {
                StopLocked("30-minute idle safety limit reached");
                return;
            }
            if (run.TimerGeneration == 0) { /* timer currently firing; it will reschedule with idle phase */ }
        }
    }

    public void OnModeChanged()
    {
        lock (_lock)
        {
            var run = _run;
            if (run is null) return;
            var reason = GetModeStopReason(run);
            if (reason is not null) StopLocked(reason);
        }
    }

    public void Cancel() => StopLocked("inactive");

    public void Dispose()
    {
        lock (_lock)
        {
            if (_disposed) return;
            ClearRunLocked();
            _disposed = true;
        }
    }

    private static long NowMs() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

    private void ClearRunLocked()
    {
        var run = _run;
        if (run is null) return;
        _run = null;
        run.TimerGeneration++;
        try { run.Controller.Cancel(); } catch { }
        run.Controller.Dispose();
    }

    private void StopLocked(string reason, JsonObject? decision = null)
    {
        ClearRunLocked();
        _inactiveReason = reason;
        _inactiveDecision = decision;
        _inactiveOverride = false;
    }

    private void ScheduleLocked(ActiveRun run)
    {
        run.ExtensionOverride = false;
        var now = NowMs();
        run.NextWarmAt = now + (long)run.DelayMs;
        run.RefreshDeadlineAt = run.NextWarmAt + (long)Math.Floor((run.TtlMs - run.DelayMs) / 2.0);
        var deadline = run.StartedAt + (long)(run.Phase == "idle" ? CacheWarmingPolicy.MaxIdleAgeMs : CacheWarmingPolicy.MaxAgeMs);
        if (run.NextWarmAt > deadline || now >= deadline)
        {
            StopLocked(run.Phase == "idle" ? "30-minute idle safety limit reached" : "one-hour safety limit reached");
            return;
        }
        var generation = ++run.TimerGeneration;
        var delay = Math.Max(0, run.NextWarmAt - NowMs());
        _ = Task.Run(async () =>
        {
            try { await Task.Delay(TimeSpan.FromMilliseconds(delay), run.Controller.Token); }
            catch (OperationCanceledException) { return; }
            catch (ObjectDisposedException) { return; }
            RefreshAsync(run, generation);
        });
    }

    private string? GetModeStopReason(ActiveRun run)
    {
        var mode = _getMode();
        if (mode == "off") return "cache warming disabled";
        if (mode == "streaming" && run.Phase == "idle") return "agent run settled";
        return null;
    }

    private CacheWarmDecision Evaluate(ActiveRun run) =>
        CacheWarmingPolicy.Evaluate(run.Model, LastPromptTokens(), run.Phase);

    private long LastPromptTokens()
    {
        var branch = _getBranch();
        for (var i = branch.Count - 1; i >= 0; i--)
        {
            var entry = branch[i];
            if (PiJson.Str(entry, "type") != "message") continue;
            var message = PiJson.Obj(entry, "message");
            if (message is null || PiJson.Str(message, "role") != "assistant") continue;
            var usage = PiJson.Obj(message, "usage");
            if (usage is null) return 0;
            return (PiJson.Long(usage, "input") ?? 0) + (PiJson.Long(usage, "cacheRead") ?? 0) + (PiJson.Long(usage, "cacheWrite") ?? 0);
        }
        return 0;
    }

    private bool ValidateLocked(ActiveRun run, out string? reason)
    {
        reason = null;
        if (_run != run) return false;
        reason = GetModeStopReason(run);
        if (reason is null && !run.IsCurrent()) reason = "conversation context changed";
        if (reason is null) return true;
        StopLocked(reason);
        return false;
    }

    private void RefreshAsync(ActiveRun run, long generation)
    {
        lock (_lock)
        {
            if (_run != run || run.TimerGeneration != generation) return;
            run.TimerGeneration = 0;
            if (!ValidateLocked(run, out _)) return;
            if (NowMs() > run.RefreshDeadlineAt) { StopLocked("cache refresh deadline missed"); return; }
        }
        CacheWarmDecision decision;
        lock (_lock)
        {
            if (!ValidateLocked(run, out _)) return;
        }
        decision = Evaluate(run);
        if (decision.Action == "stop")
        {
            lock (_lock)
            {
                if (_run != run) return;
                var reason = decision.EconomicsAvailable ? "expected savings below threshold" : "cache economics unavailable";
                StopLocked(reason, decision.ToJson());
            }
            return;
        }
        lock (_lock)
        {
            if (_run != run) return;
            if (NowMs() > run.RefreshDeadlineAt) { StopLocked("cache refresh deadline missed"); return; }
        }
        var warmOptions = CopyWarmOptions(run.Options);
        JsonObject? final = null;
        try
        {
            var client = LlmClients.ForApi(run.Model.Api);
            var enumerator = client.StreamAsync(run.Model, run.Context.Select(m => (JsonObject)m.DeepClone()).ToList(), warmOptions, run.Controller.Token).GetAsyncEnumerator(run.Controller.Token);
            try
            {
                while (true)
                {
                    if (!enumerator.MoveNextAsync().AsTask().GetAwaiter().GetResult()) break;
                    var ev = enumerator.Current;
                    if (ev.Type is "done" or "error" && ev.Final is not null) final = (JsonObject)ev.Final.DeepClone();
                }
            }
            finally { enumerator.DisposeAsync().AsTask().GetAwaiter().GetResult(); }
        }
        catch { final = null; }
        lock (_lock)
        {
            if (_run != run) return;
            if (!ValidateLocked(run, out _)) return;
        }
        if (final is not null && PiJson.Str(final, "stopReason") is not ("error" or "aborted"))
        {
            var provider = PiJson.Str(final, "provider") ?? run.Model.Provider;
            var modelId = PiJson.Str(final, "responseModel") ?? PiJson.Str(final, "model") ?? run.Model.Id;
            var usage = PiJson.Obj(final, "usage")?.DeepClone() as JsonObject ?? Transcript.CreateEmptyUsage();
            JsonObject entry;
            lock (_lock) { entry = _appendUsage("cache_warm", provider, modelId, usage, run.ExtensionOverride ? "extension override" : null); }
            try { OnWarmed?.Invoke(entry); } catch { }
        }
        lock (_lock)
        {
            if (_run == run) ScheduleLocked(run);
        }
    }

    private static LlmRequestOptions CopyWarmOptions(LlmRequestOptions o) => new()
    {
        ApiKey = o.ApiKey,
        Headers = o.Headers,
        Env = o.Env,
        SessionId = o.SessionId,
        Reasoning = o.Reasoning,
        ThinkingEnabled = o.ThinkingEnabled,
        ThinkingBudgetTokens = o.ThinkingBudgetTokens,
        ThinkingDisplay = o.ThinkingDisplay,
        InterleavedThinking = o.InterleavedThinking,
        Temperature = o.Temperature,
        MaxTokens = 1,
        ToolChoice = o.ToolChoice,
        SamplingParams = o.SamplingParams,
        CacheRetention = o.CacheRetention,
        ThinkingBudgets = o.ThinkingBudgets,
        Transport = o.Transport,
        TimeoutMs = o.TimeoutMs,
        MaxRetries = 0,
        MaxRetryDelayMs = o.MaxRetryDelayMs,
        DisableContinuation = true,
        Metadata = o.Metadata,
    };
}
