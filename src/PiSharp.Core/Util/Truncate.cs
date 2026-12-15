using System.Text;
using PiSharp.Core.Json;

namespace PiSharp.Core.Util;

public sealed record TruncationResult
{
    public required string Content { get; init; }
    public required bool Truncated { get; init; }
    public required string? TruncatedBy { get; init; }
    public required int TotalLines { get; init; }
    public required int TotalBytes { get; init; }
    public required int OutputLines { get; init; }
    public required int OutputBytes { get; init; }
    public required bool LastLinePartial { get; init; }
    public required bool FirstLineExceedsLimit { get; init; }
    public required long MaxLines { get; init; }
    public required int MaxBytes { get; init; }

    public System.Text.Json.Nodes.JsonObject ToJson()
    {
        var o = new System.Text.Json.Nodes.JsonObject
        {
            ["content"] = Content,
            ["truncated"] = Truncated,
            ["truncatedBy"] = TruncatedBy,
            ["totalLines"] = TotalLines,
            ["totalBytes"] = TotalBytes,
            ["outputLines"] = OutputLines,
            ["outputBytes"] = OutputBytes,
            ["lastLinePartial"] = LastLinePartial,
            ["firstLineExceedsLimit"] = FirstLineExceedsLimit,
            ["maxLines"] = MaxLines,
            ["maxBytes"] = MaxBytes,
        };
        return o;
    }
}

/// <summary>Head/tail truncation matching pi-coding-agent truncate.ts byte-for-byte.</summary>
public static class Truncate
{
    public const int DefaultMaxLines = 2000;
    public const long JsMaxSafeInteger = 9007199254740991L;
    public const int DefaultMaxBytes = 50 * 1024;
    public const int GrepMaxLineLength = 500;

    public static string FormatSize(long bytes)
    {
        if (bytes < 1024) return $"{bytes}B";
        if (bytes < 1024 * 1024) return $"{(bytes / 1024.0).ToString("0.0", System.Globalization.CultureInfo.InvariantCulture)}KB";
        return $"{(bytes / (1024.0 * 1024.0)).ToString("0.0", System.Globalization.CultureInfo.InvariantCulture)}MB";
    }

    private static List<string> SplitLinesForCounting(string content)
    {
        if (content.Length == 0) return [];
        var lines = content.Split('\n').ToList();
        if (content.EndsWith('\n')) lines.RemoveAt(lines.Count - 1);
        return lines;
    }

    private static bool IsBlankLine(string line) => string.IsNullOrWhiteSpace(line);

    public static TruncationResult TruncateHead(string content, long? maxLines = null, int? maxBytes = null)
    {
        var ml = maxLines ?? DefaultMaxLines;
        var mb = maxBytes ?? DefaultMaxBytes;
        var totalBytes = PiJson.Utf8Bytes(content);
        var lines = SplitLinesForCounting(content);
        var totalLines = lines.Count;

        if (totalLines <= ml && totalBytes <= mb)
        {
            return new TruncationResult
            {
                Content = content, Truncated = false, TruncatedBy = null, TotalLines = totalLines, TotalBytes = totalBytes,
                OutputLines = totalLines, OutputBytes = totalBytes, LastLinePartial = false, FirstLineExceedsLimit = false,
                MaxLines = ml, MaxBytes = mb,
            };
        }

        var firstLineBytes = lines.Count > 0 ? PiJson.Utf8Bytes(lines[0]) : 0;
        if (firstLineBytes > mb)
        {
            return new TruncationResult
            {
                Content = "", Truncated = true, TruncatedBy = "bytes", TotalLines = totalLines, TotalBytes = totalBytes,
                OutputLines = 0, OutputBytes = 0, LastLinePartial = false, FirstLineExceedsLimit = true, MaxLines = ml, MaxBytes = mb,
            };
        }

        var outputLines = new List<string>();
        var outputBytes = 0;
        var truncatedBy = "lines";
        for (var i = 0; i < lines.Count && i < ml; i++)
        {
            var line = lines[i];
            var lineBytes = PiJson.Utf8Bytes(line) + (i > 0 ? 1 : 0);
            if (outputBytes + lineBytes > mb)
            {
                truncatedBy = "bytes";
                break;
            }
            outputLines.Add(line);
            outputBytes += lineBytes;
        }

        if (outputLines.Count >= ml && outputBytes <= mb) truncatedBy = "lines";
        var outputContent = string.Join("\n", outputLines);
        var finalBytes = PiJson.Utf8Bytes(outputContent);
        return new TruncationResult
        {
            Content = outputContent, Truncated = true, TruncatedBy = truncatedBy, TotalLines = totalLines, TotalBytes = totalBytes,
            OutputLines = outputLines.Count, OutputBytes = finalBytes, LastLinePartial = false, FirstLineExceedsLimit = false,
            MaxLines = ml, MaxBytes = mb,
        };
    }

    public static TruncationResult TruncateTail(string content, long? maxLines = null, int? maxBytes = null)
    {
        var ml = maxLines ?? DefaultMaxLines;
        var mb = maxBytes ?? DefaultMaxBytes;
        var totalBytes = PiJson.Utf8Bytes(content);
        var lines = SplitLinesForCounting(content);
        var totalLines = lines.Count;

        if (totalLines <= ml && totalBytes <= mb)
        {
            return new TruncationResult
            {
                Content = content, Truncated = false, TruncatedBy = null, TotalLines = totalLines, TotalBytes = totalBytes,
                OutputLines = totalLines, OutputBytes = totalBytes, LastLinePartial = false, FirstLineExceedsLimit = false,
                MaxLines = ml, MaxBytes = mb,
            };
        }

        var outputLines = new List<string>();
        var outputBytes = 0;
        var truncatedBy = "lines";
        var lastLinePartial = false;
        for (var i = lines.Count - 1; i >= 0 && outputLines.Count < ml; i--)
        {
            var line = lines[i];
            var lineBytes = PiJson.Utf8Bytes(line) + (outputLines.Count > 0 ? 1 : 0);
            if (outputBytes + lineBytes > mb)
            {
                truncatedBy = "bytes";
                var remaining = mb - outputBytes - (outputLines.Count > 0 ? 1 : 0);
                if (outputLines.Count == 0 || (!IsBlankLine(line) && outputLines.All(IsBlankLine) && remaining > 0))
                {
                    var truncatedLine = TruncateStringToBytesFromEnd(line, remaining);
                    outputLines.Insert(0, truncatedLine);
                    outputBytes += PiJson.Utf8Bytes(truncatedLine) + (outputLines.Count > 1 ? 1 : 0) - (outputLines.Count > 1 ? 1 : 0);
                    // Mirror upstream bookkeeping: lineBytes - original bytes + truncated bytes (newline offset cancels).
                    lastLinePartial = true;
                }
                break;
            }
            outputLines.Insert(0, line);
            outputBytes += lineBytes;
        }

        if (outputLines.Count >= ml && outputBytes <= mb) truncatedBy = "lines";
        var outputContent = string.Join("\n", outputLines);
        var finalBytes = PiJson.Utf8Bytes(outputContent);
        return new TruncationResult
        {
            Content = outputContent, Truncated = true, TruncatedBy = truncatedBy, TotalLines = totalLines, TotalBytes = totalBytes,
            OutputLines = outputLines.Count, OutputBytes = finalBytes, LastLinePartial = lastLinePartial, FirstLineExceedsLimit = false,
            MaxLines = ml, MaxBytes = mb,
        };
    }

    public static string TruncateStringToBytesFromEnd(string str, int maxBytes)
    {
        var bytes = Encoding.UTF8.GetBytes(str);
        if (bytes.Length <= maxBytes) return str;
        var start = bytes.Length - maxBytes;
        while (start < bytes.Length && (bytes[start] & 0xc0) == 0x80) start++;
        return Encoding.UTF8.GetString(bytes, start, bytes.Length - start);
    }

    public static (string Text, bool WasTruncated) TruncateLine(string line, int maxChars = GrepMaxLineLength)
    {
        if (line.Length <= maxChars) return (line, false);
        return (SliceHead(line, maxChars) + "... [truncated]", true);
    }

    public static string SliceHead(string text, int maxUnits)
    {
        var end = Math.Max(0, maxUnits);
        if (end > text.Length) end = text.Length;
        if (end == 0) return "";
        return char.IsHighSurrogate(text[end - 1]) && end < text.Length && char.IsLowSurrogate(text[end])
            ? text[..(end - 1)]
            : text[..end];
    }

    public static string SliceTail(string text, int maxUnits)
    {
        if (maxUnits <= 0) return "";
        var start = Math.Max(0, text.Length - maxUnits);
        return start < text.Length && char.IsLowSurrogate(text[start]) && start > 0 && char.IsHighSurrogate(text[start - 1])
            ? text[(start + 1)..]
            : text[start..];
    }
}
