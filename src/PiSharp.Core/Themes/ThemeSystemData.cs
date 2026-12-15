namespace PiSharp.Core.Themes;

internal static class ThemeSystemData
{
    internal sealed record Family(double Hue, double SatMin, double SatMax, int Slot);
    internal sealed record Curve(double[] Coefficients, double MinReachable, double MaxReachable);
    internal sealed record Rule(string Token, string[] On, string Level);
    internal static readonly Dictionary<string, Family> Families = new()
    {
        ["neutral"] = new(231.49, 0.02, 0.08, 8),
        ["blue"] = new(231.49, 0.1, 0.68, 4),
        ["green"] = new(158.68, 0.1, 0.76, 2),
        ["red"] = new(20, 0.1, 0.92, 1),
        ["yellow"] = new(82.36, 0.5, 1, 3),
        ["orange"] = new(52, 0.12, 0.85, 3),
        ["violet"] = new(295, 0.2, 0.6, 5),
        ["calamine"] = new(202.43, 0.1, 0.74, 6),
        ["thinkingSlate"] = new(231.49, 0.08, 0.2, 4),
        ["thinkingBlue"] = new(231.49, 0.2, 0.45, 4),
        ["thinkingPeriwinkle"] = new(263.25, 0.3, 0.6, 6),
        ["thinkingViolet"] = new(295, 0.4, 0.75, 5),
        ["thinkingMagenta"] = new(337.5, 0.5, 0.85, 13),
        ["thinkingRed"] = new(20, 0.95, 1, 1),
    };
    internal static readonly Dictionary<string, string> TokenFamilies = new()
    {
        ["selectedBg"] = "blue",
        ["searchMatchBg"] = "orange",
        ["userMessageBg"] = "blue",
        ["customMessageBg"] = "violet",
        ["toolPendingBg"] = "neutral",
        ["toolSuccessBg"] = "green",
        ["toolErrorBg"] = "red",
        ["text"] = "neutral",
        ["userMessageText"] = "neutral",
        ["customMessageText"] = "neutral",
        ["toolTitle"] = "neutral",
        ["syntaxOperator"] = "neutral",
        ["syntaxPunctuation"] = "neutral",
        ["muted"] = "neutral",
        ["dim"] = "neutral",
        ["thinkingText"] = "neutral",
        ["toolOutput"] = "neutral",
        ["mdLinkUrl"] = "neutral",
        ["mdQuote"] = "neutral",
        ["mdQuoteBorder"] = "neutral",
        ["mdHr"] = "neutral",
        ["mdCodeBlockBorder"] = "neutral",
        ["toolDiffContext"] = "neutral",
        ["syntaxComment"] = "neutral",
        ["scrollbarTrack"] = "neutral",
        ["scrollbarThumb"] = "neutral",
        ["searchMatchText"] = "neutral",
        ["borderMuted"] = "neutral",
        ["accent"] = "violet",
        ["borderAccent"] = "violet",
        ["customMessageLabel"] = "violet",
        ["mdCode"] = "violet",
        ["mdListBullet"] = "violet",
        ["syntaxType"] = "violet",
        ["border"] = "blue",
        ["mdLink"] = "blue",
        ["syntaxKeyword"] = "blue",
        ["syntaxVariable"] = "calamine",
        ["success"] = "green",
        ["mdCodeBlock"] = "green",
        ["toolDiffAdded"] = "green",
        ["bashMode"] = "green",
        ["syntaxNumber"] = "green",
        ["error"] = "red",
        ["toolDiffRemoved"] = "red",
        ["warning"] = "yellow",
        ["mdHeading"] = "yellow",
        ["syntaxFunction"] = "yellow",
        ["syntaxString"] = "orange",
        ["thinkingOff"] = "neutral",
        ["thinkingMinimal"] = "thinkingSlate",
        ["thinkingLow"] = "thinkingBlue",
        ["thinkingMedium"] = "thinkingPeriwinkle",
        ["thinkingHigh"] = "thinkingViolet",
        ["thinkingXhigh"] = "thinkingMagenta",
        ["thinkingMax"] = "thinkingRed",
    };
    internal static readonly Dictionary<string, int> TokenSlots = new() { ["syntaxString"] = 2, ["syntaxNumber"] = 5, ["searchMatchBg"] = 3 };
    internal static readonly Dictionary<string, (Curve Dark, Curve Light)> Levels = new()
    {
        ["panel"] = (new([0.29131, -0.39746, 2.33185, -0.85524, -1.2076, 0.86276], 0, 0.979), new([-3.74073, 27.94549, -78.44258, 112.6798, -79.60015, 22.11277], 0.348, 1)),
        ["track"] = (new([0.39028, -0.23015, 0.83573, 2.43829, -4.38292, 2.01582], 0, 0.946), new([-5.24921, 38.37322, -107.28833, 152.10005, -106.17127, 29.18061], 0.368, 1)),
        ["thinking0"] = (new([0.52988, -0.05809, -0.30924, 4.63567, -6.52933, 2.89108], 0, 0.873), new([-28.27749, 182.85284, -469.62416, 603.15916, -384.59976, 97.35147], 0.51, 1)),
        ["thinking1"] = (new([0.55278, -0.03667, -0.45659, 4.95347, -6.90265, 3.0706], 0, 0.858), new([-37.10484, 235.86282, -596.62344, 754.3633, -474.00763, 118.3551], 0.535, 1)),
        ["thinking2"] = (new([0.57486, -0.01765, -0.58987, 5.25227, -7.27175, 3.25532], 0, 0.842), new([-59.89653, 377.05024, -945.07843, 1182.03145, -734.96375, 181.68658], 0.556, 1)),
        ["thinking3"] = (new([0.59621, -0.00062, -0.71148, 5.53588, -7.6392, 3.44606], 0, 0.827), new([-72.07122, 445.84082, -1099.57352, 1353.88793, -829.53392, 202.26164], 0.58, 1)),
        ["thinking4"] = (new([0.61691, 0.01462, -0.82288, 5.80651, -8.00641, 3.64333], 0, 0.811), new([-110.14338, 674.21488, -1645.75941, 2004.32367, -1215.15899, 293.3183], 0.6, 1)),
        ["thinking5"] = (new([0.63702, 0.02826, -0.92498, 6.06465, -8.37246, 3.84651], 0, 0.795), new([-175.47701, 1063.54495, -2570.70594, 3098.80776, -1860.15527, 444.76392], 0.62, 1)),
        ["thinking6"] = (new([0.65658, 0.04044, -1.01835, 6.30989, -8.73529, 4.05439], 0, 0.779), new([-183.81712, 1094.70055, -2602.68539, 3088.71276, -1826.91131, 430.75931], 0.643, 1)),
        ["subtle"] = (new([0.56762, -0.02475, -0.5383, 5.12628, -7.10931, 3.17324], 0, 0.848), new([-232.85459, 1376.54473, -3249.11801, 3827.91186, -2248.29472, 526.55751], 0.657, 1)),
        ["thumb"] = (new([0.60323, 0.00278, -0.73328, 5.57157, -7.68067, 3.46933], 0, 0.823), new([-82.89897, 511.01355, -1255.98095, 1540.76821, -940.68087, 228.58523], 0.586, 1)),
        ["readable"] = (new([0.66937, 0.04704, -1.06871, 6.43941, -8.9332, 4.17229], 0, 0.77), new([-1554.52576, 8733.56817, -19604.93507, 21977.72696, -12300.99599, 2749.81288], 0.751, 1)),
        ["emphasis"] = (new([0.7303, 0.07695, -1.31626, 7.1681, -10.14436, 4.92846], 0, 0.712), new([-4948.31942, 26870.91986, -58334.48399, 63280.17197, -34298.01053, 7430.30146], 0.811, 1)),
        ["textOnPanel"] = (new([0.86713, 0.05232, -0.89428, 4.79014, -5.5432, 1.75023], 0, 0.542), new([-8570.89457, 43954.60805, -90084.00702, 92220.6791, -47152.15802, 9632.27113], 0.867, 1)),
        ["text"] = (new([0.89242, 0.02311, -0.44862, 2.34417, -0.06084, -2.63844], 0, 0.5), new([-2004.67048, 6664.47299, -6060.70202, -1792.61209, 5133.82359, -1939.85583], 0.894, 1)),
    };
    internal static readonly string[] Panels = ["userMessageBg","toolPendingBg","toolSuccessBg","toolErrorBg","selectedBg","searchMatchBg","customMessageBg"];
    internal static readonly string[] ToolPanels = ["toolPendingBg","toolSuccessBg","toolErrorBg"];
    internal static readonly string[] MessagePanels = ["userMessageBg","customMessageBg"];
    internal static readonly string[] ThinkingTokens = ["thinkingOff","thinkingMinimal","thinkingLow","thinkingMedium","thinkingHigh","thinkingXhigh","thinkingMax"];
    internal static readonly string[] ThinkingLevels = ["thinking0","thinking1","thinking2","thinking3","thinking4","thinking5","thinking6"];
    internal static readonly string[] ForegroundTokens = ["text","userMessageText","toolTitle"];

    internal static readonly Dictionary<string, string> ReadableFloor = new() { ["dark"] = "readable", ["light"] = "subtle" };
    internal const string ForegroundLevel = "emphasis";

    private static List<Rule> Each(IEnumerable<string> tokens, IEnumerable<string> on, string level) =>
        tokens.Select(token => new Rule(token, on.ToArray(), level)).ToList();

    internal static readonly Rule[] Rules = BuildRules();
    internal static readonly string[] SolveOrder = BuildSolveOrder();

    private static Rule[] BuildRules()
    {
        var rules = new List<Rule>();
        rules.AddRange(Each(Panels, ["background"], "panel"));
        rules.Add(new Rule("text", ["background"], "text"));
        rules.Add(new Rule("text", ["selectedBg"], "textOnPanel"));
        rules.Add(new Rule("userMessageText", ["userMessageBg"], "textOnPanel"));
        rules.Add(new Rule("toolTitle", ToolPanels, "textOnPanel"));
        rules.AddRange(Each(["accent","success","error","warning"], ["background","selectedBg", ..ToolPanels], "readable"));
        rules.Add(new Rule("muted", ["background","selectedBg","customMessageBg", ..ToolPanels], "readable"));
        rules.Add(new Rule("dim", ["background","selectedBg","customMessageBg", ..ToolPanels], "subtle"));
        rules.Add(new Rule("thinkingText", ["background"], "readable"));
        rules.Add(new Rule("customMessageText", ["customMessageBg", ..ToolPanels], "readable"));
        rules.Add(new Rule("customMessageLabel", ["background","customMessageBg","selectedBg", ..ToolPanels], "readable"));
        rules.Add(new Rule("toolOutput", ["background", ..ToolPanels], "readable"));
        rules.AddRange(Each(["mdHeading","mdLink","mdLinkUrl","mdCode","mdQuote","mdCodeBlockBorder","mdListBullet"], ["background", ..MessagePanels], "readable"));
        rules.Add(new Rule("mdCodeBlock", ["background", ..MessagePanels, ..ToolPanels], "readable"));
        rules.AddRange(Each(["toolDiffAdded","toolDiffRemoved","toolDiffContext"], ["background", ..ToolPanels], "readable"));
        rules.AddRange(Each(["syntaxComment","syntaxKeyword","syntaxFunction","syntaxVariable","syntaxString","syntaxNumber","syntaxType","syntaxOperator","syntaxPunctuation"], ["background", ..MessagePanels, ..ToolPanels], "readable"));
        rules.Add(new Rule("searchMatchText", ["searchMatchBg"], "readable"));
        rules.AddRange(Each(["bashMode","border","borderAccent"], ["background"], "readable"));
        rules.Add(new Rule("borderMuted", ["background"], "subtle"));
        rules.AddRange(Each(["mdQuoteBorder","mdHr"], ["background", ..MessagePanels, ..ToolPanels], "readable"));
        rules.Add(new Rule("scrollbarTrack", ["background"], "track"));
        rules.Add(new Rule("scrollbarThumb", ["scrollbarTrack"], "thumb"));
        for (var i = 0; i < ThinkingTokens.Length; i++) rules.Add(new Rule(ThinkingTokens[i], ["background"], ThinkingLevels[i]));
        return rules.ToArray();
    }

    private static string[] BuildSolveOrder()
    {
        var order = new List<string>();
        void Visit(string token)
        {
            if (order.Contains(token)) return;
            foreach (var rule in Rules.Where(r => r.Token == token))
                foreach (var surface in rule.On.Where(s => s != "background"))
                    Visit(surface);
            order.Add(token);
        }
        foreach (var rule in Rules) Visit(rule.Token);
        return order.ToArray();
    }
}
