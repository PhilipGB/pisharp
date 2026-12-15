using System.Globalization;
using System.Text.RegularExpressions;

namespace PiSharp.Core.Themes;

public readonly record struct RgbColor(double R, double G, double B);
public readonly record struct OklchChannels(double L, double C, double H);
public readonly record struct OkhslChannels(double H, double S, double L);
public enum ColorKind { Indexed, Rgb, Oklch }

public sealed class Color
{
    public ColorKind Kind { get; }
    public int Index { get; }
    public double R { get; }
    public double G { get; }
    public double B { get; }
    public double L { get; }
    public double C { get; }
    public double H { get; }

    private Color(ColorKind kind, int index = 0, double r = 0, double g = 0, double b = 0, double l = 0, double c = 0, double h = 0)
    { Kind = kind; Index = index; R = r; G = g; B = b; L = l; C = c; H = h; }

    public static Color Indexed(int index) => new(ColorKind.Indexed, index: index);
    public static Color FromRgb(double r, double g, double b) => new(ColorKind.Rgb, r: r, g: g, b: b);
    public static Color FromOklch(double l, double c, double h) => new(ColorKind.Oklch, l: l, c: c, h: h);
}

public static class ThemeColors
{
    private const string NumberPattern = @"[+-]?(?:[0-9]+(?:\.[0-9]*)?|\.[0-9]+)(?:e[+-]?[0-9]+)?";
    private static readonly Regex OklchPattern = new($@"\Aoklch\(\s*({NumberPattern})(%)?\s+({NumberPattern})\s+({NumberPattern})(?:deg)?\s*\)\z", RegexOptions.IgnoreCase | RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex OkhslPattern = new($@"\Aokhsl\(\s*({NumberPattern})(?:deg)?\s+({NumberPattern})(%)?\s+({NumberPattern})(%)?\s*\)\z", RegexOptions.IgnoreCase | RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly RgbColor[] BasicColors =
    [
        new(0,0,0), new(128,0,0), new(0,128,0), new(128,128,0), new(0,0,128), new(128,0,128), new(0,128,128), new(192,192,192),
        new(128,128,128), new(255,0,0), new(0,255,0), new(255,255,0), new(0,0,255), new(255,0,255), new(0,255,255), new(255,255,255),
    ];
    private static readonly int[] CubeValues = [0, 95, 135, 175, 215, 255];
    private static readonly int[] GrayValues = Enumerable.Range(0, 24).Select(i => 8 + i * 10).ToArray();

    private static string Num(double v) => v.ToString("G", CultureInfo.InvariantCulture);
    private static void RequireFinite(double value, string name) { if (double.IsNaN(value) || double.IsInfinity(value)) throw new InvalidOperationException($"{name} must be finite"); }

    public static Color IndexedColor(double index)
    {
        if (index != Math.Floor(index) || index < 0 || index > 255) throw new InvalidOperationException($"ANSI color index must be an integer from 0 to 255: {Num(index)}");
        return Color.Indexed((int)index);
    }

    public static Color RgbColor(double r, double g, double b)
    {
        foreach (var (name, value) in new[] { ("r", r), ("g", g), ("b", b) })
        {
            RequireFinite(value, name);
            if (value < 0 || value > 255) throw new InvalidOperationException($"{name} must be between 0 and 255: {Num(value)}");
        }
        return Color.FromRgb(r, g, b);
    }

    public static Color OklchColor(double l, double c, double h)
    {
        RequireFinite(l, "l"); RequireFinite(c, "c"); RequireFinite(h, "h");
        if (l < 0 || l > 1) throw new InvalidOperationException($"l must be between 0 and 1: {Num(l)}");
        if (c < 0) throw new InvalidOperationException($"c must not be negative: {Num(c)}");
        return Color.FromOklch(l, c, ((h % 360) + 360) % 360);
    }

    public static Color OkhslColor(double h, double s, double l)
    {
        RequireFinite(h, "h"); RequireFinite(s, "s"); RequireFinite(l, "l");
        if (s < 0 || s > 1) throw new InvalidOperationException($"s must be between 0 and 1: {Num(s)}");
        if (l < 0 || l > 1) throw new InvalidOperationException($"l must be between 0 and 1: {Num(l)}");
        var rgb = Oklab.OkhslToRgb(h, s, l);
        return RgbColor(rgb.R, rgb.G, rgb.B);
    }

    public static OkhslChannels ColorToOkhsl(Color color)
    {
        var rgb = Oklab.RgbToOkhsl(ColorToRgb(color));
        return new OkhslChannels(rgb.H, rgb.S, rgb.L);
    }

    public static Color ParseColor(string value)
    {
        var hex = Regex.Match(value, @"\A#([0-9a-f]{3}|[0-9a-f]{6})\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        if (hex.Success)
        {
            var digits = hex.Groups[1].Value;
            if (digits.Length == 3) digits = string.Concat(digits.Select(c => $"{c}{c}"));
            return RgbColor(Convert.ToInt32(digits[..2], 16), Convert.ToInt32(digits.Substring(2, 2), 16), Convert.ToInt32(digits.Substring(4, 2), 16));
        }
        var oklch = OklchPattern.Match(value);
        if (oklch.Success)
        {
            var lightness = double.Parse(oklch.Groups[1].Value, CultureInfo.InvariantCulture) / (oklch.Groups[2].Success ? 100 : 1);
            return OklchColor(lightness, double.Parse(oklch.Groups[3].Value, CultureInfo.InvariantCulture), double.Parse(oklch.Groups[4].Value, CultureInfo.InvariantCulture));
        }
        var okhsl = OkhslPattern.Match(value);
        if (okhsl.Success)
        {
            var saturation = double.Parse(okhsl.Groups[2].Value, CultureInfo.InvariantCulture) / (okhsl.Groups[3].Success ? 100 : 1);
            var lightness = double.Parse(okhsl.Groups[4].Value, CultureInfo.InvariantCulture) / (okhsl.Groups[5].Success ? 100 : 1);
            return OkhslColor(double.Parse(okhsl.Groups[1].Value, CultureInfo.InvariantCulture), saturation, lightness);
        }
        throw new InvalidOperationException($"Invalid color value: {value}");
    }

    public static Color ParseColor(double value) => IndexedColor(value);

    private static RgbColor IndexedToRgb(int index)
    {
        if (index < 16) return BasicColors[index];
        if (index < 232)
        {
            var cubeIndex = index - 16;
            return new RgbColor(CubeValues[cubeIndex / 36], CubeValues[(cubeIndex % 36) / 6], CubeValues[cubeIndex % 6]);
        }
        var gray = 8 + (index - 232) * 10;
        return new RgbColor(gray, gray, gray);
    }

    private static bool IsInSrgbGamut(double[] linear) => linear.All(c => c >= -1e-7 && c <= 1 + 1e-7);

    private static RgbColor OklchToRgb(double l, double c, double h)
    {
        var radians = h * Math.PI / 180;
        var cos = Math.Cos(radians);
        var sin = Math.Sin(radians);
        double[] AtChroma(double chroma) => Oklab.OklabToLinearSrgb([l, chroma * cos, chroma * sin]);
        var direct = AtChroma(c);
        if (IsInSrgbGamut(direct)) return Oklab.LinearSrgbToRgb(direct);
        var linear = AtChroma(0);
        var low = 0.0;
        var high = c;
        for (var i = 0; i < 20; i++)
        {
            var chroma = (low + high) / 2;
            var candidate = AtChroma(chroma);
            if (IsInSrgbGamut(candidate)) { low = chroma; linear = candidate; }
            else high = chroma;
        }
        return Oklab.LinearSrgbToRgb(linear);
    }

    public static RgbColor ColorToRgb(Color color) => color.Kind switch
    {
        ColorKind.Indexed => IndexedToRgb(color.Index),
        ColorKind.Rgb => new RgbColor(color.R, color.G, color.B),
        _ => OklchToRgb(color.L, color.C, color.H),
    };

    public static OklchChannels ColorToOklch(Color color)
    {
        if (color.Kind == ColorKind.Oklch) return new OklchChannels(color.L, color.C, color.H);
        var lab = Oklab.RgbToOklab(ColorToRgb(color));
        return new OklchChannels(lab[0], Math.Sqrt(lab[1] * lab[1] + lab[2] * lab[2]), ((Math.Atan2(lab[2], lab[1]) * 180 / Math.PI) + 360) % 360);
    }

    public static string ColorToHex(Color color)
    {
        var rgb = ColorToRgb(color);
        string Channel(double v) => ((int)Math.Floor(v + 0.5)).ToString("x2");
        return $"#{Channel(rgb.R)}{Channel(rgb.G)}{Channel(rgb.B)}";
    }

    public static Color MixColors(Color first, Color second, double amount, bool srgb = false)
    {
        RequireFinite(amount, "amount");
        if (amount < 0 || amount > 1) throw new InvalidOperationException($"amount must be between 0 and 1: {Num(amount)}");
        if (srgb)
        {
            var a = ColorToRgb(first);
            var b = ColorToRgb(second);
            return RgbColor(a.R + (b.R - a.R) * amount, a.G + (b.G - a.G) * amount, a.B + (b.B - a.B) * amount);
        }
        var ca = ColorToOklch(first);
        var cb = ColorToOklch(second);
        var firstHue = ca.C < 1e-7 ? cb.H : ca.H;
        var secondHue = cb.C < 1e-7 ? firstHue : cb.H;
        var hueDelta = ((secondHue - firstHue + 540) % 360) - 180;
        return OklchColor(ca.L + (cb.L - ca.L) * amount, ca.C + (cb.C - ca.C) * amount, firstHue + hueDelta * amount);
    }

    private static int FindClosest(int[] values, double target)
    {
        var closestIndex = 0;
        var closestDistance = double.PositiveInfinity;
        for (var i = 0; i < values.Length; i++)
        {
            var distance = Math.Abs(target - values[i]);
            if (distance < closestDistance) { closestIndex = i; closestDistance = distance; }
        }
        return closestIndex;
    }

    private static double ColorDistance(RgbColor first, RgbColor second)
    {
        double dr = first.R - second.R, dg = first.G - second.G, db = first.B - second.B;
        return dr * dr * 0.299 + dg * dg * 0.587 + db * db * 0.114;
    }

    private static int RgbToAnsi256(RgbColor color)
    {
        var rIndex = FindClosest(CubeValues, color.R);
        var gIndex = FindClosest(CubeValues, color.G);
        var bIndex = FindClosest(CubeValues, color.B);
        var cubeColor = new RgbColor(CubeValues[rIndex], CubeValues[gIndex], CubeValues[bIndex]);
        var cubeIndex = 16 + 36 * rIndex + 6 * gIndex + bIndex;
        var gray = (int)Math.Floor(0.299 * color.R + 0.587 * color.G + 0.114 * color.B + 0.5);
        var grayOffset = FindClosest(GrayValues, gray);
        var grayValue = GrayValues[grayOffset];
        var spread = Math.Max(color.R, Math.Max(color.G, color.B)) - Math.Min(color.R, Math.Min(color.G, color.B));
        if (spread < 10 && ColorDistance(color, new RgbColor(grayValue, grayValue, grayValue)) < ColorDistance(color, cubeColor))
            return 232 + grayOffset;
        return cubeIndex;
    }

    private static string ColorAnsi(Color color, string mode, bool background)
    {
        if (color.Kind == ColorKind.Indexed) return $"\x1b[{(background ? 48 : 38)};5;{color.Index}m";
        var rgb = ColorToRgb(color);
        if (mode == "truecolor")
        {
            static int Round(double v) => (int)Math.Floor(v + 0.5);
            return $"\x1b[{(background ? 48 : 38)};2;{Round(rgb.R)};{Round(rgb.G)};{Round(rgb.B)}m";
        }
        return $"\x1b[{(background ? 48 : 38)};5;{RgbToAnsi256(rgb)}m";
    }

    public static string ForegroundAnsi(Color color, string mode) => ColorAnsi(color, mode, false);
    public static string BackgroundAnsi(Color color, string mode) => ColorAnsi(color, mode, true);

    public static string StyleTextWithAnsi(string text, string? fgAnsi, string? bgAnsi, TextAttributes? options = null)
    {
        var prefix = "";
        var suffix = "";
        if (!string.IsNullOrEmpty(fgAnsi)) { prefix += fgAnsi; suffix = "\x1b[39m"; }
        if (!string.IsNullOrEmpty(bgAnsi)) { prefix += bgAnsi; suffix = $"\x1b[49m{suffix}"; }
        if (options?.Bold == true) prefix += "\x1b[1m";
        if (options?.Dim == true) prefix += "\x1b[2m";
        if (options?.Bold == true || options?.Dim == true) suffix = $"\x1b[22m{suffix}";
        if (options?.Italic == true) { prefix += "\x1b[3m"; suffix = $"\x1b[23m{suffix}"; }
        if (options?.Underline == true) { prefix += "\x1b[4m"; suffix = $"\x1b[24m{suffix}"; }
        if (options?.Inverse == true) { prefix += "\x1b[7m"; suffix = $"\x1b[27m{suffix}"; }
        if (options?.Strikethrough == true) { prefix += "\x1b[9m"; suffix = $"\x1b[29m{suffix}"; }
        return $"{prefix}{text}{suffix}";
    }

    public static string StyleText(string text, Color? fg, Color? bg, TextAttributes? options, string mode) =>
        StyleTextWithAnsi(text, fg is null ? null : ForegroundAnsi(fg, mode), bg is null ? null : BackgroundAnsi(bg, mode), options);
}

public sealed class TextAttributes
{
    public bool Bold { get; init; }
    public bool Dim { get; init; }
    public bool Italic { get; init; }
    public bool Underline { get; init; }
    public bool Inverse { get; init; }
    public bool Strikethrough { get; init; }
}
