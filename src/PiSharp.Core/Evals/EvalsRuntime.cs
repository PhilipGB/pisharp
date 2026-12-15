using System.Text.Json;
using System.Globalization;
using System.Text.Json.Nodes;
using PiSharp.Core.Json;

namespace PiSharp.Core.Evals;

public sealed class DiscoveredEvalCase
{
    public required string File { get; init; }
    public required string FullName { get; init; }
    public required string EvalSet { get; init; }
    public required string CaseId { get; init; }
}

public sealed class EvalTask
{
    public required string File { get; init; }
    public required string FullName { get; init; }
    public required string EvalSet { get; init; }
    public required string CaseId { get; init; }
    public required string Variant { get; init; }
    public required string Model { get; init; }
    public required int RunNumber { get; init; }
}

public sealed class EvalObservation
{
    public string EvalSet { get; init; } = "";
    public string CaseId { get; init; } = "";
    public string Variant { get; init; } = "";
    public string Model { get; init; } = "";
    public int RunNumber { get; init; }
    public double? InputTokens { get; init; }
    public double? OutputTokens { get; init; }
    public double? CacheReadTokens { get; init; }
    public double? CacheWriteTokens { get; init; }
    public double? TotalTokens { get; init; }
    public double? ToolCalls { get; init; }
    public double? TotalMs { get; init; }
    public double? EstimatedCostUsd { get; init; }
    public required string Outcome { get; init; }
    public double? Score { get; init; }
}

public static class EvalsContracts
{
    public static readonly string[] DocumentationVariants = { "without_docs", "with_docs" };

    public static List<DiscoveredEvalCase> ParseDiscoveredCases(JsonNode? value)
    {
        if (value is not JsonArray array) throw new InvalidOperationException("Discovered eval cases must be an array.");
        var identities = new HashSet<string>(StringComparer.Ordinal);
        var result = new List<DiscoveredEvalCase>();
        foreach (var item in array)
        {
            if (item is not JsonObject obj || obj["name"] is not JsonValue nv || !nv.TryGetValue<string>(out var name) ||
                obj["file"] is not JsonValue fv || !fv.TryGetValue<string>(out var file))
                throw new InvalidOperationException("Discovered eval case is invalid.");
            var parts = name.Split(" > ");
            if (parts.Length != 2 || string.IsNullOrWhiteSpace(parts[0]) || string.IsNullOrWhiteSpace(parts[1]))
                throw new InvalidOperationException($"Documentation eval must use \"<eval set> > <case>\": {name}");
            var identity = JsonSerializer.Serialize(new[] { parts[0], parts[1] });
            if (!identities.Add(identity)) throw new InvalidOperationException($"Duplicate eval case identity: {name}");
            result.Add(new DiscoveredEvalCase { File = file, FullName = name, EvalSet = parts[0], CaseId = parts[1] });
        }
        return result;
    }

    public static List<EvalTask> CreateTaskPlan(IReadOnlyList<DiscoveredEvalCase> cases, string model, int runsPerVariant)
    {
        if (!model.Contains('/') || model.StartsWith('/') || model.EndsWith('/'))
            throw new InvalidOperationException("Model identity must contain a provider and model.");
        if (runsPerVariant < 1) throw new InvalidOperationException("Runs per variant must be a positive integer.");
        var tasks = new List<EvalTask>();
        foreach (var c in cases)
        {
            for (var runNumber = 1; runNumber <= runsPerVariant; runNumber++)
            {
                var variants = runNumber % 2 == 1 ? new[] { "without_docs", "with_docs" } : new[] { "with_docs", "without_docs" };
                foreach (var variant in variants)
                    tasks.Add(new EvalTask { File = c.File, FullName = c.FullName, EvalSet = c.EvalSet, CaseId = c.CaseId, Variant = variant, Model = model, RunNumber = runNumber });
            }
        }
        return tasks;
    }

    public static string ResolveModelSelection(string? provider, string? id, string? envProvider, string? envModel)
    {
        var p = (provider ?? envProvider)?.Trim();
        var m = (id ?? envModel)?.Trim();
        if (string.IsNullOrEmpty(p) || string.IsNullOrEmpty(m))
            throw new InvalidOperationException("Select a harness model explicitly or set both PI_PROVIDER and PI_MODEL as defaults.");
        return $"{p}/{m}";
    }

    public static string ResolveDocumentationVariant(string? value)
    {
        if (value is "without_docs" or "with_docs") return value;
        throw new InvalidOperationException("PI_EVAL_VARIANT must be \"without_docs\" or \"with_docs\".");
    }

    public static string ExcludePiDocumentation(string defaultPrompt)
    {
        const string startMarker = "\n<docs>\n";
        const string endMarker = "\n</docs>";
        var start = defaultPrompt.IndexOf(startMarker, StringComparison.Ordinal);
        if (start == -1) throw new InvalidOperationException("Default Pi system prompt has no Pi documentation section.");
        var end = defaultPrompt.IndexOf(endMarker, start, StringComparison.Ordinal);
        if (end == -1) throw new InvalidOperationException("Default Pi system prompt has no complete Pi documentation section.");
        var cwdStart = defaultPrompt.LastIndexOf("\n<cwd>\n", StringComparison.Ordinal);
        if (cwdStart < end) throw new InvalidOperationException("Default Pi system prompt has no working-directory section.");
        return defaultPrompt[..start] + defaultPrompt[(end + endMarker.Length)..];
    }

    private static double? Mean(IReadOnlyList<double> values) => values.Count == 0 ? null : values.Sum() / values.Count;

    private static double Difference(double treatment, double control) =>
        double.Parse((treatment - control).ToString("G15", CultureInfo.InvariantCulture), CultureInfo.InvariantCulture);

    private static string PairKey(string evalSet, string caseId, string model, int runNumber) =>
        JsonSerializer.Serialize(new object[] { evalSet, caseId, model, runNumber });

    private sealed class PairGroup
    {
        public string EvalSet = ""; public string CaseId = ""; public string Model = ""; public int RunNumber;
        public Dictionary<string, int> Expected = new();
        public Dictionary<string, List<EvalObservation>> Observations = new();
    }

    private static List<PairGroup> GroupPairs(IReadOnlyList<EvalObservation> expectedRuns, IReadOnlyList<EvalObservation> observations)
    {
        var groups = new Dictionary<string, PairGroup>();
        PairGroup Get(EvalObservation identity)
        {
            var key = PairKey(identity.EvalSet, identity.CaseId, identity.Model, identity.RunNumber);
            if (groups.TryGetValue(key, out var g)) return g;
            g = new PairGroup { EvalSet = identity.EvalSet, CaseId = identity.CaseId, Model = identity.Model, RunNumber = identity.RunNumber };
            groups[key] = g;
            return g;
        }
        foreach (var exp in expectedRuns)
        {
            var g = Get(exp);
            g.Expected[exp.Variant] = g.Expected.GetValueOrDefault(exp.Variant) + 1;
        }
        foreach (var obs in observations)
        {
            var g = Get(obs);
            if (!g.Observations.TryGetValue(obs.Variant, out var runs)) { runs = new(); g.Observations[obs.Variant] = runs; }
            runs.Add(obs);
        }
        return groups.Values.OrderBy(g => g.EvalSet, StringComparer.Ordinal)
            .ThenBy(g => g.CaseId, StringComparer.Ordinal).ThenBy(g => g.Model, StringComparer.Ordinal)
            .ThenBy(g => g.RunNumber).ToList();
    }

    private sealed class Pair { public required EvalObservation Control; public required EvalObservation Treatment; public required string EvalSet; }

    public static JsonObject SummarizeEvalObservations(string protocolDigest, IReadOnlyList<EvalObservation> expectedRuns, IReadOnlyList<EvalObservation> observations)
    {
        var groups = GroupPairs(expectedRuns, observations);
        var blockedPairs = new JsonArray();
        var pairsBySet = new Dictionary<string, List<Pair>>();
        var totalsBySet = new Dictionary<string, int>();
        foreach (var group in groups)
        {
            totalsBySet[group.EvalSet] = totalsBySet.GetValueOrDefault(group.EvalSet) + 1;
            var reasons = new List<string>();
            foreach (var variant in DocumentationVariants)
            {
                var expected = group.Expected.GetValueOrDefault(variant);
                var observed = group.Observations.GetValueOrDefault(variant) ?? new List<EvalObservation>();
                if (expected != 1) reasons.Add($"{variant}: design expected 1 run, found {expected}");
                if (observed.Count != expected) reasons.Add($"{variant}: expected {expected} observation{(expected == 1 ? "" : "s")}, found {observed.Count}");
                if (expected == 1 && observed.Count == 1 && observed[0].Outcome != "scored") reasons.Add($"{variant}: {observed[0].Outcome}");
            }
            if (reasons.Count > 0)
            {
                blockedPairs.Add(new JsonObject
                {
                    ["evalSet"] = group.EvalSet, ["caseId"] = group.CaseId, ["model"] = group.Model, ["runNumber"] = group.RunNumber,
                    ["reasons"] = new JsonArray(reasons.Select(r => (JsonNode?)JsonValue.Create(r)).ToArray()),
                });
            }
            else
            {
                if (!pairsBySet.TryGetValue(group.EvalSet, out var list)) { list = new(); pairsBySet[group.EvalSet] = list; }
                list.Add(new Pair { Control = group.Observations["without_docs"][0], Treatment = group.Observations["with_docs"][0], EvalSet = group.EvalSet });
            }
        }
        var comparisons = new JsonArray();
        foreach (var (evalSet, totalPairs) in totalsBySet.OrderBy(kv => kv.Key, StringComparer.Ordinal))
        {
            var pairs = pairsBySet.GetValueOrDefault(evalSet) ?? new List<Pair>();
            var blockedPairCount = totalPairs - pairs.Count;
            var publishHeadline = blockedPairCount == 0 && pairs.Count > 0;
            double? controlPassRate = publishHeadline ? (double)pairs.Count(p => p.Control.Score >= 1) / pairs.Count : null;
            double? treatmentPassRate = publishHeadline ? (double)pairs.Count(p => p.Treatment.Score >= 1) / pairs.Count : null;
            double? lift = controlPassRate is null || treatmentPassRate is null ? null : Difference(treatmentPassRate.Value, controlPassRate.Value);
            var flags = new List<string>();
            if (controlPassRate is not null && treatmentPassRate is not null)
            {
                if (controlPassRate == treatmentPassRate) flags.Add("no-lift");
                if (treatmentPassRate < controlPassRate) flags.Add("negative-delta");
                if (controlPassRate == 1) flags.Add("control-saturated");
                if (treatmentPassRate == 1) flags.Add("treatment-saturated");
            }
            var outcomes = new Dictionary<string, HashSet<bool>>();
            foreach (var pair in pairs)
            {
                var ck = JsonSerializer.Serialize(new[] { pair.Control.CaseId, pair.Control.Variant });
                if (!outcomes.TryGetValue(ck, out var cs)) { cs = new(); outcomes[ck] = cs; }
                cs.Add(pair.Control.Score >= 1);
                var tk = JsonSerializer.Serialize(new[] { pair.Treatment.CaseId, pair.Treatment.Variant });
                if (!outcomes.TryGetValue(tk, out var ts)) { ts = new(); outcomes[tk] = ts; }
                ts.Add(pair.Treatment.Score >= 1);
            }
            if (outcomes.Values.Any(v => v.Count > 1)) flags.Add("flaky");
            comparisons.Add(new JsonObject
            {
                ["evalSet"] = evalSet, ["totalPairs"] = totalPairs, ["eligiblePairs"] = pairs.Count, ["blockedPairs"] = blockedPairCount,
                ["controlPassRate"] = controlPassRate, ["treatmentPassRate"] = treatmentPassRate, ["lift"] = lift,
                ["flags"] = new JsonArray(flags.Select(f => (JsonNode?)JsonValue.Create(f)).ToArray()),
                ["totalTokens"] = Metric(pairs, p => p.Control.TotalTokens, p => p.Treatment.TotalTokens),
                ["toolCalls"] = Metric(pairs, p => p.Control.ToolCalls, p => p.Treatment.ToolCalls),
                ["totalMs"] = Metric(pairs, p => p.Control.TotalMs, p => p.Treatment.TotalMs),
                ["estimatedCostUsd"] = Metric(pairs, p => p.Control.EstimatedCostUsd, p => p.Treatment.EstimatedCostUsd),
            });
        }
        var totals = new JsonArray(VariantTotals(observations, "without_docs"), VariantTotals(observations, "with_docs"));
        return new JsonObject
        {
            ["schemaVersion"] = 3, ["protocolDigest"] = protocolDigest, ["control"] = "without_docs", ["treatment"] = "with_docs",
            ["comparisons"] = comparisons, ["blockedPairs"] = blockedPairs, ["operationalTotals"] = totals,
        };
    }

    private static JsonObject Metric(List<Pair> pairs, Func<Pair, double?> controlSel, Func<Pair, double?> treatmentSel)
    {
        var control = new List<double>(); var treatment = new List<double>();
        foreach (var p in pairs)
        {
            var c = controlSel(p); var t = treatmentSel(p);
            if (c is null || t is null) continue;
            control.Add(c.Value); treatment.Add(t.Value);
        }
        var cm = Mean(control); var tm = Mean(treatment);
        return new JsonObject
        {
            ["eligiblePairs"] = control.Count, ["controlMean"] = cm, ["treatmentMean"] = tm,
            ["meanDelta"] = cm is null || tm is null ? null : Difference(tm.Value, cm.Value),
        };
    }

    private static JsonObject OperationalTotal(List<EvalObservation> runs, Func<EvalObservation, double?> select)
    {
        var values = runs.Select(select).Where(v => v is not null).Select(v => v!.Value).ToList();
        return new JsonObject { ["availableRuns"] = values.Count, ["total"] = values.Count == 0 ? null : values.Sum() };
    }

    private static JsonObject VariantTotals(IReadOnlyList<EvalObservation> observations, string variant)
    {
        var runs = observations.Where(o => o.Variant == variant).ToList();
        return new JsonObject
        {
            ["variant"] = variant, ["runs"] = runs.Count,
            ["inputTokens"] = OperationalTotal(runs, o => o.InputTokens),
            ["outputTokens"] = OperationalTotal(runs, o => o.OutputTokens),
            ["cacheReadTokens"] = OperationalTotal(runs, o => o.CacheReadTokens),
            ["cacheWriteTokens"] = OperationalTotal(runs, o => o.CacheWriteTokens),
            ["totalTokens"] = OperationalTotal(runs, o => o.TotalTokens),
            ["toolCalls"] = OperationalTotal(runs, o => o.ToolCalls),
            ["totalMs"] = OperationalTotal(runs, o => o.TotalMs),
            ["estimatedCostUsd"] = OperationalTotal(runs, o => o.EstimatedCostUsd),
        };
    }

    public static string FormatReport(JsonObject report, bool color = false)
    {
        var comparisons = report["comparisons"] as JsonArray ?? new JsonArray();
        if (comparisons.Count == 0) return "";
        var bold = color ? "\x1b[1m" : ""; var boldOff = color ? "\x1b[22m" : "";
        var lines = new List<string> { $"{bold}Documentation Eval Comparisons{boldOff}" };
        static string Pct(double? v) => v is null ? "unavailable" : (v.Value * 100).ToString("0.0", CultureInfo.InvariantCulture) + "%";
        static string Signed(double v, int digits) => (v >= 0 ? "+" : "") + v.ToString("F" + digits, CultureInfo.InvariantCulture);
        string Paired(string label, JsonObject metric, string unit = "")
        {
            var meanDelta = PiJson.Double(metric, "meanDelta"); var c = PiJson.Double(metric, "controlMean"); var t = PiJson.Double(metric, "treatmentMean");
            if (meanDelta is null || c is null || t is null) return $"    {label.PadLeft(10)}  unavailable";
            return $"    {label.PadLeft(10)}  {Signed(meanDelta.Value, 1)}{unit} (with {t.Value.ToString("F1", CultureInfo.InvariantCulture)}{unit}, without {c.Value.ToString("F1", CultureInfo.InvariantCulture)}{unit}, {PiJson.Long(metric, "eligiblePairs")} pairs)";
        }
        foreach (var comp in comparisons.OfType<JsonObject>())
        {
            var evalSet = PiJson.Str(comp, "evalSet") ?? "";
            lines.Add($"  {evalSet}");
            lines.Add($"         Pairs  {PiJson.Long(comp, "eligiblePairs")}/{PiJson.Long(comp, "totalPairs")} eligible");
            var lift = PiJson.Double(comp, "lift");
            if (lift is null)
            {
                lines.Add((PiJson.Long(comp, "blockedPairs") ?? 0) > 0 ? "     Pass rate  withheld because pairs are blocked" : "     Pass rate  unavailable");
            }
            else
            {
                lines.Add($"     Pass rate  {Signed(lift.Value * 100, 1)} pp (with {Pct(PiJson.Double(comp, "treatmentPassRate"))}, without {Pct(PiJson.Double(comp, "controlPassRate"))})");
            }
            var flags = (comp["flags"] as JsonArray)?.OfType<JsonValue>().Select(v => v.GetValue<string>()).ToList() ?? new();
            if (flags.Count > 0) lines.Add($"         Flags  {string.Join(", ", flags)}");
            lines.Add(Paired("Tokens", comp["totalTokens"] as JsonObject ?? new JsonObject()));
            lines.Add(Paired("Tools", comp["toolCalls"] as JsonObject ?? new JsonObject()));
            lines.Add(Paired("Latency", comp["totalMs"] as JsonObject ?? new JsonObject(), "ms"));
            var cost = comp["estimatedCostUsd"] as JsonObject ?? new JsonObject();
            var cd = PiJson.Double(cost, "meanDelta"); var cc = PiJson.Double(cost, "controlMean"); var ct = PiJson.Double(cost, "treatmentMean");
            if (cd is null || cc is null || ct is null) lines.Add("     Est. cost  unavailable");
            else lines.Add($"     Est. cost  {(cd.Value >= 0 ? "+" : "-")}${Math.Abs(cd.Value).ToString("F4", CultureInfo.InvariantCulture)} (with ${ct.Value.ToString("F4", CultureInfo.InvariantCulture)}, without ${cc.Value.ToString("F4", CultureInfo.InvariantCulture)}, {PiJson.Long(cost, "eligiblePairs")} pairs)");
        }
        lines.Add("  Operational totals");
        string OpMetric(JsonObject? metric, long runs, Func<double, string> format)
        {
            metric ??= new JsonObject();
            var total = PiJson.Double(metric, "total");
            if (total is null) return $"unavailable (0/{runs} measured)";
            var avail = PiJson.Long(metric, "availableRuns") ?? 0;
            return format(total.Value) + (avail == runs ? "" : $" ({avail}/{runs} measured)");
        }
        foreach (var totals in (report["operationalTotals"] as JsonArray ?? new JsonArray()).OfType<JsonObject>())
        {
            var runs = PiJson.Long(totals, "runs") ?? 0;
            var tokens = OpMetric(totals["totalTokens"] as JsonObject, runs, t => $"{t.ToString("G", CultureInfo.InvariantCulture)} tokens");
            var tools = OpMetric(totals["toolCalls"] as JsonObject, runs, t => $"{t.ToString("G", CultureInfo.InvariantCulture)} tools");
            var latency = OpMetric(totals["totalMs"] as JsonObject, runs, t => $"{(t / 1000).ToString("F2", CultureInfo.InvariantCulture)}s");
            var cost = OpMetric(totals["estimatedCostUsd"] as JsonObject, runs, t => $"${t.ToString("F4", CultureInfo.InvariantCulture)} cost");
            lines.Add($"    {PiJson.Str(totals, "variant")}: {runs} runs, {tokens}, {tools}, {latency}, {cost}");
        }
        var blocked = report["blockedPairs"] as JsonArray ?? new JsonArray();
        if (blocked.Count > 0)
        {
            lines.Add("  Blocked pairs");
            foreach (var b in blocked.OfType<JsonObject>())
            {
                var reasons = (b["reasons"] as JsonArray)?.OfType<JsonValue>().Select(v => v.GetValue<string>()).ToList() ?? new();
                lines.Add($"    {PiJson.Str(b, "evalSet")}/{PiJson.Str(b, "caseId")}/{PiJson.Str(b, "model")}/run-{PiJson.Long(b, "runNumber")}: {string.Join("; ", reasons)}");
            }
        }
        return string.Join("\n", lines);
    }
}
