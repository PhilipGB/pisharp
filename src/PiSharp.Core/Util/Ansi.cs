using System.Text.RegularExpressions;

namespace PiSharp.Core.Util;

public static class Ansi
{
    private static readonly Regex AnsiRegex = new(
        @"(?:\u001B\][\s\S]*?(?:\u0007|\u001B\\|\u009C))|(?:(?:\u001B\[|\u009B)[<=>]|[\u001B\u009B][\[\]()#;?]*)(?:\d{1,4}(?:[;:]\d{0,4})*)?[\dA-PR-TZcf-nq-uy=><~]",
        RegexOptions.Compiled);

    public static string StripAnsi(string value)
    {
        if (!value.Contains('\u001B') && !value.Contains('\u009B')) return value;
        return AnsiRegex.Replace(value, "");
    }

    public static string SanitizeBinaryOutput(string value)
    {
        var sb = new System.Text.StringBuilder(value.Length);
        foreach (var c in value)
        {
            if ((c <= 0x08) || c == 0x0B || c == 0x0C || (c >= 0x0E && c <= 0x1F) || (c >= 0xFFF9 && c <= 0xFFFB)) continue;
            sb.Append(c);
        }
        return sb.ToString();
    }

    public static string SanitizeChunk(string raw) => SanitizeBinaryOutput(StripAnsi(raw)).Replace("\r", "");
}
