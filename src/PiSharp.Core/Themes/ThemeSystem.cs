namespace PiSharp.Core.Themes;

public sealed class TerminalColors
{
    public RgbColor? Foreground { get; set; }
    public RgbColor? Background { get; set; }
    public RgbColor[]? Palette { get; set; }
}

public sealed class SystemThemeInput
{
    public RgbColor? Foreground { get; init; }
    public RgbColor? Background { get; init; }
    public RgbColor[]? Palette { get; init; }
    public double? Saturation { get; init; }
    public string? AppearanceHint { get; init; }
}

public sealed class SystemThemeColors
{
    public required Dictionary<string, JsonColorValue> Colors { get; init; }
    public required List<string> Dim { get; init; }
    public string? Appearance { get; init; }
}

public static class ThemeSystem
{
    private const double TextMinimumWcagContrast = 4.5;

    public static double RelativeLuminance(RgbColor rgb)
    {
        double Linear(double channel)
        {
            var value = channel / 255;
            return value <= 0.04045 ? value / 12.92 : Math.Pow((value + 0.055) / 1.055, 2.4);
        }
        return 0.2126 * Linear(rgb.R) + 0.7152 * Linear(rgb.G) + 0.0722 * Linear(rgb.B);
    }

    public static double WcagContrast(RgbColor first, RgbColor second)
    {
        var a = RelativeLuminance(first);
        var b = RelativeLuminance(second);
        return (Math.Max(a, b) + 0.05) / (Math.Min(a, b) + 0.05);
    }

    private static double OklabLightness(RgbColor color) => ThemeColors.ColorToOklch(Color.FromRgb(color.R, color.G, color.B)).L;

    public static string TerminalAppearance(RgbColor background, RgbColor? foreground = null)
    {
        var white = new RgbColor(255, 255, 255);
        var black = new RgbColor(0, 0, 0);
        var whiteContrast = WcagContrast(white, background);
        var blackContrast = WcagContrast(black, background);
        if (foreground is { } fg)
        {
            var foregroundL = OklabLightness(fg);
            var backgroundL = OklabLightness(background);
            if (Math.Abs(foregroundL - backgroundL) > 0.05)
            {
                var appearance = foregroundL > backgroundL ? "dark" : "light";
                var best = appearance == "dark" ? whiteContrast : blackContrast;
                if (best >= TextMinimumWcagContrast) return appearance;
            }
        }
        return whiteContrast >= blackContrast ? "dark" : "light";
    }

    private static double Clamp(double value, double min, double max) => Math.Min(max, Math.Max(min, value));
    private static string HexOf(RgbColor rgb)
    {
        static string Channel(double c) => ((int)Math.Floor(c + 0.5)).ToString("x2");
        return $"#{Channel(rgb.R)}{Channel(rgb.G)}{Channel(rgb.B)}";
    }

    private static double BellWeight(double lightness)
    {
        double Gaussian(double x) => Math.Exp(-Math.Pow(x - 0.5, 2) / (2 * 0.25 * 0.25));
        return (Gaussian(lightness) - Gaussian(0)) / (1 - Gaussian(0));
    }

    private static double SaturationCurve(ThemeSystemData.Family family, double lightness)
    {
        var floor = family.SatMax > 0 ? family.SatMin / family.SatMax : 1;
        return floor + (1 - floor) * BellWeight(lightness);
    }

    private static double? LevelTarget(string level, string appearance, double surfaceL)
    {
        var curves = ThemeSystemData.Levels[level];
        var curve = appearance == "dark" ? curves.Dark : curves.Light;
        if (surfaceL < curve.MinReachable || surfaceL > curve.MaxReachable) return null;
        double sum = 0;
        for (var power = 0; power < curve.Coefficients.Length; power++) sum += curve.Coefficients[power] * Math.Pow(surfaceL, power);
        return sum;
    }

    private sealed record SourceColor(double H, double S, double L, double Chroma);

    private static SourceColor SourceOf(RgbColor color)
    {
        var c = Color.FromRgb(color.R, color.G, color.B);
        var okhsl = Oklab.RgbToOkhsl(color);
        var chroma = ThemeColors.ColorToOklch(c).C;
        return new SourceColor(okhsl.H, okhsl.S, okhsl.L, chroma);
    }

    private static RgbColor Anchored(SourceColor source, ThemeSystemData.Family family, double lightness, double saturation)
    {
        var anchor = SaturationCurve(family, source.L);
        var falloff = anchor > 0 ? Math.Min(1, SaturationCurve(family, lightness) / anchor) : 1;
        var rgb = Oklab.OkhslToRgb(source.H, source.S * falloff * saturation, lightness);
        var color = ThemeColors.RgbColor(rgb.R, rgb.G, rgb.B);
        var cap = source.Chroma * falloff * saturation;
        var oklch = ThemeColors.ColorToOklch(color);
        return oklch.C <= cap ? rgb : ThemeColors.ColorToRgb(ThemeColors.OklchColor(oklch.L, cap, source.H));
    }

    private static RgbColor WithTextContrast(RgbColor color, List<RgbColor> surfaces, bool lighter)
    {
        bool Meets(RgbColor candidate) => surfaces.All(s => WcagContrast(candidate, s) >= TextMinimumWcagContrast);
        if (Meets(color)) return color;
        var okhsl = Oklab.RgbToOkhsl(color);
        RgbColor At(double lightness)
        {
            var rgb = Oklab.OkhslToRgb(okhsl.H, okhsl.S, lightness);
            return new RgbColor(rgb.R, rgb.G, rgb.B);
        }
        var extreme = lighter ? 1.0 : 0.0;
        if (!Meets(At(extreme))) return At(extreme);
        var low = okhsl.L;
        var high = extreme;
        for (var i = 0; i < 20; i++)
        {
            var middle = (low + high) / 2;
            if (Meets(At(middle))) high = middle;
            else low = middle;
        }
        return At(high);
    }

    private static SystemThemeColors IndexedColors(double saturation, string? appearance)
    {
        var colors = new Dictionary<string, JsonColorValue>();
        var dim = new List<string>();
        foreach (var (token, familyName) in ThemeSystemData.TokenFamilies)
        {
            if (ThemeSystemData.Panels.Contains(token)) { colors[token] = JsonColorValue.Empty; continue; }
            var neutral = familyName == "neutral";
            if (!neutral && saturation > 0)
                colors[token] = JsonColorValue.FromNumber(ThemeSystemData.TokenSlots.TryGetValue(token, out var slot) ? slot : ThemeSystemData.Families[familyName].Slot);
            else colors[token] = JsonColorValue.Empty;
            if (neutral && !ThemeSystemData.ForegroundTokens.Contains(token)) dim.Add(token);
        }
        return new SystemThemeColors { Colors = colors, Dim = dim, Appearance = appearance };
    }

    public static SystemThemeColors GenerateSystemThemeColors(SystemThemeInput input)
    {
        var saturation = Clamp(input.Saturation ?? 1, 0, 1);
        if (input.Background is not { } background)
            return IndexedColors(saturation, input.AppearanceHint);
        var palette = input.Palette is { Length: 16 } ? input.Palette.Select(SourceOf).ToArray() : null;
        var foreground = input.Foreground;
        var appearance = TerminalAppearance(background, foreground);
        var lighter = appearance == "dark";
        var extreme = lighter ? 1.0 : 0.0;
        var backgroundL = OklabLightness(background);

        RgbColor Paint(string token, double oklabL)
        {
            var lightness = Oklab.OklabToOkhslLightness(oklabL);
            var family = ThemeSystemData.Families[ThemeSystemData.TokenFamilies[token]];
            if (palette is null)
            {
                var sat = (family.SatMin + (family.SatMax - family.SatMin) * BellWeight(lightness)) * saturation;
                var rgb = Oklab.OkhslToRgb(family.Hue, sat, lightness);
                return new RgbColor(rgb.R, rgb.G, rgb.B);
            }
            var slot = ThemeSystemData.TokenSlots.TryGetValue(token, out var ts) ? ts : family.Slot;
            return Anchored(palette[slot], family, lightness, saturation);
        }

        double? Target(string level, double surfaceL, double t)
        {
            var reached = LevelTarget(level, appearance, surfaceL);
            if (reached is null && t == 0) return null;
            var distance = (reached ?? extreme) - surfaceL;
            var floor = (LevelTarget(ThemeSystemData.ReadableFloor[appearance], appearance, surfaceL) ?? extreme) - surfaceL;
            var compressed = Math.Abs(distance) > Math.Abs(floor) ? distance - (distance - floor) * Math.Min(t, 1) : distance;
            return surfaceL + compressed * (1 - Math.Max(0, t - 1));
        }

        var extremeText = lighter ? new RgbColor(255, 255, 255) : new RgbColor(0, 0, 0);
        bool Readable(RgbColor color) => WcagContrast(extremeText, color) >= TextMinimumWcagContrast;
        RgbColor LimitPanel(string token, double l)
        {
            var color = Paint(token, l);
            if (Readable(color)) return color;
            var low = backgroundL;
            var high = l;
            for (var i = 0; i < 20; i++)
            {
                var middle = (low + high) / 2;
                if (Readable(Paint(token, middle))) low = middle;
                else high = middle;
            }
            return Paint(token, low);
        }

        Dictionary<string, RgbColor>? Solve(double t)
        {
            var colors = new Dictionary<string, RgbColor> { ["background"] = background };
            foreach (var token in ThemeSystemData.SolveOrder)
            {
                var targets = new List<double>();
                foreach (var rule in ThemeSystemData.Rules)
                {
                    if (rule.Token != token) continue;
                    foreach (var surface in rule.On)
                    {
                        var surfaceColor = colors.TryGetValue(surface, out var sc) ? sc : background;
                        var value = Target(rule.Level, OklabLightness(surfaceColor), t);
                        if (value is null || value < 0 || value > 1) return null;
                        targets.Add(value.Value);
                    }
                }
                var l = lighter ? targets.Max() : targets.Min();
                colors[token] = ThemeSystemData.Panels.Contains(token) ? LimitPanel(token, l) : Paint(token, l);
            }
            return colors;
        }

        var relaxation = 0.0;
        var colorsSolved = Solve(0);
        if (colorsSolved is null)
        {
            var low = 0.0;
            var high = 2.0;
            colorsSolved = Solve(high);
            for (var i = 0; i < 20; i++)
            {
                var middle = (low + high) / 2;
                var attempt = Solve(middle);
                if (attempt is not null) { high = middle; colorsSolved = attempt; }
                else low = middle;
            }
            relaxation = high;
        }
        var solved = colorsSolved ?? new Dictionary<string, RgbColor>();
        List<RgbColor> SurfacesOf(string token) =>
            ThemeSystemData.Rules.Where(r => r.Token == token)
                .SelectMany(r => r.On.Select(surface => solved.TryGetValue(surface, out var c) ? c : background))
                .ToList();

        var result = new Dictionary<string, JsonColorValue>();
        foreach (var token in ThemeSystemData.TokenFamilies.Keys)
            result[token] = solved.TryGetValue(token, out var color) ? JsonColorValue.FromString(HexOf(color)) : JsonColorValue.Empty;

        foreach (var token in ThemeSystemData.ForegroundTokens)
        {
            var surfaces = SurfacesOf(token);
            var text = solved.TryGetValue(token, out var tc) ? tc : (RgbColor?)null;
            if (foreground is { } fg)
            {
                var targets = surfaces.Select(surface => Target(ThemeSystemData.ForegroundLevel, OklabLightness(surface), relaxation)).ToList();
                if (targets.All(v => v is not null && v >= 0 && v <= 1))
                {
                    var needed = lighter ? targets.Max(v => v!.Value) : targets.Min(v => v!.Value);
                    var foregroundL = OklabLightness(fg);
                    if (lighter ? foregroundL >= needed : foregroundL <= needed)
                    {
                        result[token] = JsonColorValue.Empty;
                        continue;
                    }
                    text = Anchored(SourceOf(fg), ThemeSystemData.Families["neutral"], Oklab.OklabToOkhslLightness(needed), saturation);
                }
            }
            if (text is { } textColor) result[token] = JsonColorValue.FromString(HexOf(WithTextContrast(textColor, surfaces, lighter)));
        }
        return new SystemThemeColors { Colors = result, Dim = [], Appearance = appearance };
    }
}
