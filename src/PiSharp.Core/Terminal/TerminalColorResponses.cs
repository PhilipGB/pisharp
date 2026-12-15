using System.Globalization;
using System.Text.RegularExpressions;
using PiSharp.Core.Themes;

namespace PiSharp.Core.Terminal;

public sealed record OscColorResponse(object Target, RgbColor? Rgb);

/// <summary>Parsers for terminal OSC color replies and light/dark color-scheme reports.</summary>
public static class TerminalColorResponses
{
    private static readonly Regex OscColorResponsePattern = new(
        @"\A\x1b\](?:(1[01])|4;([0-9]{1,3}));([^\x07\x1b]*)(?:\x07|\x1b\\)\z",
        RegexOptions.IgnoreCase | RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex ColorSchemeReportPattern = new(
        @"\A(?:\x1b\[\?997;([12])n)+\z",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex HexChannelPattern = new(@"\A[0-9a-f]+\z", RegexOptions.IgnoreCase | RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex RgbaPrefixPattern = new(@"\Argba?:", RegexOptions.IgnoreCase | RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static RgbColor? ParseOscColorValue(string rawValue)
    {
        var value = rawValue.Trim();
        if (value.StartsWith('#'))
        {
            var hex = value[1..];
            if (Regex.IsMatch(hex, @"\A[0-9a-f]{6}\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant))
            {
                return new RgbColor(
                    int.Parse(hex[..2], NumberStyles.HexNumber, CultureInfo.InvariantCulture),
                    int.Parse(hex.Substring(2, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture),
                    int.Parse(hex.Substring(4, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture));
            }
            if (Regex.IsMatch(hex, @"\A[0-9a-f]{12}\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant))
            {
                var r = ParseOscHexChannel(hex[..4]);
                var g = ParseOscHexChannel(hex.Substring(4, 4));
                var b = ParseOscHexChannel(hex.Substring(8, 4));
                if (r is not null && g is not null && b is not null) return new RgbColor(r.Value, g.Value, b.Value);
            }
            return null;
        }
        var rgbValue = RgbaPrefixPattern.Replace(value, "", 1);
        var parts = rgbValue.Split('/');
        if (parts.Length < 3) return null;
        var red = ParseOscHexChannel(parts[0]);
        var green = ParseOscHexChannel(parts[1]);
        var blue = ParseOscHexChannel(parts[2]);
        if (red is null || green is null || blue is null) return null;
        return new RgbColor(red.Value, green.Value, blue.Value);
    }

    private static int? ParseOscHexChannel(string channel)
    {
        if (!HexChannelPattern.IsMatch(channel)) return null;
        var max = Math.Pow(16, channel.Length) - 1;
        if (max <= 0) return null;
        var parsed = int.Parse(channel, NumberStyles.HexNumber, CultureInfo.InvariantCulture);
        return (int)Math.Round(parsed / max * 255, MidpointRounding.AwayFromZero);
    }

    public static OscColorResponse? ParseOscColorResponse(string data)
    {
        var match = OscColorResponsePattern.Match(data);
        if (!match.Success) return null;
        object target = match.Groups[1].Success
            ? (match.Groups[1].Value == "10" ? "foreground" : "background")
            : int.Parse(match.Groups[2].Value, CultureInfo.InvariantCulture);
        return new OscColorResponse(target, ParseOscColorValue(match.Groups[3].Value));
    }

    public static string? ParseTerminalColorSchemeReport(string data)
    {
        var match = ColorSchemeReportPattern.Match(data);
        if (!match.Success) return null;
        var captures = match.Groups[1].Captures;
        return captures[^1].Value == "2" ? "light" : "dark";
    }
}
