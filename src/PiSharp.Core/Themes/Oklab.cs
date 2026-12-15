namespace PiSharp.Core.Themes;

internal static class Oklab
{
    private static readonly double[][] LinearSrgbToLms =
    [
        [0.4122214694707629, 0.5363325372617349, 0.0514459932675022],
        [0.2119034958178251, 0.6806995506452344, 0.1073969535369405],
        [0.0883024591900564, 0.2817188391361215, 0.6299787016738222],
    ];
    private static readonly double[][] LmsToLab =
    [
        [0.210454268309314, 0.793617774702305, -0.0040720430116193],
        [1.9779985324311684, -2.42859224204858, 0.450593709617411],
        [0.0259040424655478, 0.7827717124575296, -0.8086757549230774],
    ];
    private static readonly double[][] LabToLms =
    [
        [1, 0.3963377773761749, 0.2158037573099136],
        [1, -0.1055613458156586, -0.0638541728258133],
        [1, -0.0894841775298119, -1.2914855480194092],
    ];
    private static readonly double[][] LmsToLinearSrgb =
    [
        [4.0767416360759583, -3.3077115392580629, 0.2309699031821043],
        [-1.2684379732850315, 2.6097573492876882, -0.341319376002657],
        [-0.0041960761386756, -0.7034186179359362, 1.7076146940746117],
    ];
    private static readonly (double[] Ab, double[] Poly)[] SaturationFit =
    [
        ([-1.8817031, -0.80936501], [1.19086277, 1.76576728, 0.59662641, 0.75515197, 0.56771245]),
        ([1.8144408, -1.19445267], [0.73956515, -0.45954404, 0.08285427, 0.12541073, -0.14503204]),
        ([0.13110758, 1.81333971], [1.35733652, -0.00915799, -1.1513021, -0.50559606, 0.00692167]),
    ];
    private const double K1 = 0.206;
    private const double K2 = 0.03;
    private const double K3 = (1 + K1) / (1 + K2);

    private static double JsRound(double value) => Math.Floor(value + 0.5);
    private static double[] Multiply(double[][] m, double[] v) => [m[0][0] * v[0] + m[0][1] * v[1] + m[0][2] * v[2], m[1][0] * v[0] + m[1][1] * v[1] + m[1][2] * v[2], m[2][0] * v[0] + m[2][1] * v[1] + m[2][2] * v[2]];
    private static double Dot(double[] row, double[] values) => row[0] * values[0] + row[1] * values[1] + row[2] * values[2];

    public static double OklabToOkhslLightness(double x) => 0.5 * (K3 * x - K1 + Math.Sqrt(Math.Pow(K3 * x - K1, 2) + 4 * K2 * K3 * x));
    private static double OkhslToOklabLightness(double x) => (x * x + K1 * x) / (K3 * (x + K2));

    private static double LinearToSrgb(double value) => value > 0.0031308 ? 1.055 * Math.Pow(value, 1 / 2.4) - 0.055 : 12.92 * value;
    private static double SrgbToLinear(double value) => value <= 0.04045 ? value / 12.92 : Math.Pow((value + 0.055) / 1.055, 2.4);

    public static double[] OklabToLinearSrgb(double[] lab)
    {
        var lms = Multiply(LabToLms, lab);
        for (var i = 0; i < 3; i++) lms[i] = Math.Pow(lms[i], 3);
        return Multiply(LmsToLinearSrgb, lms);
    }

    private static double[] LinearSrgbToOklab(double[] rgb)
    {
        var lms = Multiply(LinearSrgbToLms, rgb);
        for (var i = 0; i < 3; i++) lms[i] = Math.Cbrt(lms[i]);
        return Multiply(LmsToLab, lms);
    }

    public static double[] RgbToOklab(RgbColor rgb)
    {
        var lin = new[] { SrgbToLinear(rgb.R / 255.0), SrgbToLinear(rgb.G / 255.0), SrgbToLinear(rgb.B / 255.0) };
        return LinearSrgbToOklab(lin);
    }

    public static RgbColor LinearSrgbToRgb(double[] linear)
    {
        int Channel(double value) => (int)JsRound(Math.Min(1, Math.Max(0, LinearToSrgb(value))) * 255);
        return new RgbColor(Channel(linear[0]), Channel(linear[1]), Channel(linear[2]));
    }

    private static double[] LmsSlopes(double a, double b) =>
        [LabToLms[0][1] * a + LabToLms[0][2] * b, LabToLms[1][1] * a + LabToLms[1][2] * b, LabToLms[2][1] * a + LabToLms[2][2] * b];

    private static double MaxSaturation(double a, double b)
    {
        var channel = 2;
        for (var i = 0; i < 3; i++)
        {
            if (i == 2 || SaturationFit[i].Ab[0] * a + SaturationFit[i].Ab[1] * b > 1) { channel = i; break; }
        }
        var k = SaturationFit[channel].Poly;
        var weights = LmsToLinearSrgb[channel];
        var saturation = k[0] + k[1] * a + k[2] * b + k[3] * a * a + k[4] * a * b;
        var slopes = LmsSlopes(a, b);
        var baseV = new[] { 1 + saturation * slopes[0], 1 + saturation * slopes[1], 1 + saturation * slopes[2] };
        var f = Dot(weights, [Math.Pow(baseV[0], 3), Math.Pow(baseV[1], 3), Math.Pow(baseV[2], 3)]);
        var f1 = Dot(weights, [3 * slopes[0] * Math.Pow(baseV[0], 2), 3 * slopes[1] * Math.Pow(baseV[1], 2), 3 * slopes[2] * Math.Pow(baseV[2], 2)]);
        var f2 = Dot(weights, [6 * slopes[0] * slopes[0] * baseV[0], 6 * slopes[1] * slopes[1] * baseV[1], 6 * slopes[2] * slopes[2] * baseV[2]]);
        return saturation - (f * f1) / (f1 * f1 - 0.5 * f * f2);
    }

    private static (double L, double C) Cusp(double a, double b)
    {
        var saturation = MaxSaturation(a, b);
        var lin = OklabToLinearSrgb([1, saturation * a, saturation * b]);
        var lightness = Math.Cbrt(1 / lin.Max());
        return (lightness, lightness * saturation);
    }

    private static double MaxChroma(double a, double b, double lightness, (double L, double C) peak)
    {
        if (lightness <= peak.L) return peak.C * lightness / peak.L;
        var t = peak.C * (lightness - 1) / (peak.L - 1);
        var slopes = LmsSlopes(a, b);
        var lms = new[] { lightness + t * slopes[0], lightness + t * slopes[1], lightness + t * slopes[2] };
        var cubes = new[] { Math.Pow(lms[0], 3), Math.Pow(lms[1], 3), Math.Pow(lms[2], 3) };
        var first = new[] { 3 * slopes[0] * lms[0] * lms[0], 3 * slopes[1] * lms[1] * lms[1], 3 * slopes[2] * lms[2] * lms[2] };
        var second = new[] { 6 * slopes[0] * slopes[0] * lms[0], 6 * slopes[1] * slopes[1] * lms[1], 6 * slopes[2] * slopes[2] * lms[2] };
        var steps = new double[3];
        for (var i = 0; i < 3; i++)
        {
            var row = LmsToLinearSrgb[i];
            var f = Dot(row, cubes) - 1;
            var f1 = Dot(row, first);
            var f2 = Dot(row, second);
            var u = f1 / (f1 * f1 - 0.5 * f * f2);
            steps[i] = u >= 0 ? -f * u : double.MaxValue;
        }
        return t + steps.Min();
    }

    private static double[] ChromaStops(double L, double a, double b)
    {
        var peak = Cusp(a, b);
        var cMax = MaxChroma(a, b, L, peak);
        var k = cMax / Math.Min(L * (peak.C / peak.L), (1 - L) * (peak.C / (1 - peak.L)));
        var midS = 0.11516993 + 1 / (7.4477897 + 4.1590124 * b + a * (-2.19557347 + 1.75198401 * b + a * (-2.13704948 - 10.02301043 * b + a * (-4.24894561 + 5.38770819 * b + 4.69891013 * a))));
        var midT = 0.11239642 + 1 / (1.6132032 - 0.68124379 * b + a * (0.40370612 + 0.90148123 * b + a * (-0.27087943 + 0.6122399 * b + a * (0.00299215 - 0.45399568 * b - 0.14661872 * a))));
        var cMid = 0.9 * k * Math.Sqrt(Math.Sqrt(1 / (1 / Math.Pow(L * midS, 4) + 1 / Math.Pow((1 - L) * midT, 4))));
        var c0 = Math.Sqrt(1 / (1 / Math.Pow(L * 0.4, 2) + 1 / Math.Pow((1 - L) * 0.8, 2)));
        return [c0, cMid, cMax];
    }

    public static RgbColor OkhslToRgb(double hue, double saturation, double lightness)
    {
        var L = OkhslToOklabLightness(lightness);
        double[] lab = [L, 0, 0];
        if (L > 0 && L < 1 && saturation > 0)
        {
            var angle = 2 * Math.PI * (((hue % 360) + 360) % 360) / 360;
            var a = Math.Cos(angle);
            var b = Math.Sin(angle);
            var stops = ChromaStops(L, a, b);
            double chroma;
            if (saturation < 0.8)
            {
                var t = 1.25 * saturation;
                var k1 = 0.8 * stops[0];
                chroma = t * k1 / (1 - (1 - k1 / stops[1]) * t);
            }
            else
            {
                var t = 5 * (saturation - 0.8);
                var k1 = 0.2 * stops[1] * stops[1] * 1.25 * 1.25 / stops[0];
                chroma = stops[1] + t * k1 / (1 - (1 - k1 / (stops[2] - stops[1])) * t);
            }
            lab = [L, chroma * a, chroma * b];
        }
        return LinearSrgbToRgb(OklabToLinearSrgb(lab));
    }

    public static (double H, double S, double L) RgbToOkhsl(RgbColor rgb)
    {
        var lab = RgbToOklab(rgb);
        var chroma = Math.Sqrt(lab[1] * lab[1] + lab[2] * lab[2]);
        var lightness = OklabToOkhslLightness(lab[0]);
        if (chroma < 1e-9 || lightness <= 0 || lightness >= 1) return (0, 0, lightness);
        var hue = ((Math.Atan2(lab[2], lab[1]) * 180) / Math.PI + 360) % 360;
        var stops = ChromaStops(lab[0], lab[1] / chroma, lab[2] / chroma);
        double saturation;
        if (chroma < stops[1])
        {
            var k1 = 0.8 * stops[0];
            saturation = 0.8 * (chroma / (k1 + (1 - k1 / stops[1]) * chroma));
        }
        else
        {
            var k1 = 0.2 * stops[1] * stops[1] * 1.25 * 1.25 / stops[0];
            var offset = chroma - stops[1];
            saturation = 0.8 + 0.2 * (offset / (k1 + (1 - k1 / (stops[2] - stops[1])) * offset));
        }
        return (hue, Math.Min(1, Math.Max(0, saturation)), lightness);
    }
}
