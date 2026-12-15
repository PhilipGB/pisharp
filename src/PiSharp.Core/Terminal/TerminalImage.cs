using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;
using PiSharp.Core.Paths;

namespace PiSharp.Core.Terminal;

public sealed class TerminalCapabilities
{
    public string? Images { get; set; }
    public bool TrueColor { get; set; }
    public bool Hyperlinks { get; set; }
}

public sealed class CapabilityOverrides
{
    public string? Images { get; set; }
    public bool ImagesSet { get; set; }
    public bool? TrueColor { get; set; }
    public bool HyperlinksSet { get; set; }
    public bool? Hyperlinks { get; set; }
}

public sealed record CellDimensions(int WidthPx, int HeightPx);
public sealed record ImageDimensions(int WidthPx, int HeightPx);
public sealed record ImageCellSize(int Columns, int Rows);
public sealed record KittyImageMetadata(int ImageId, int Columns, int Rows, int WidthPx, int HeightPx);
public sealed record KittyImagePlacement(
    int ImageId, int TransmissionGeneration, int TransmissionBytes, long EstimatedDecodedBytes,
    int Rows, string Sequence, string ReplacementLine);
public sealed record ImageLineExtent(int FirstRow, int LastRow, int StartCol, double EndCol);
public sealed record ImageRenderOptions
{
    public int? MaxWidthCells { get; init; }
    public int? MaxHeightCells { get; init; }
    public bool? PreserveAspectRatio { get; init; }
    public int? ImageId { get; init; }
    public bool? MoveCursor { get; init; }
}
public sealed record ImageRenderResult(string Sequence, int Columns, int Rows, int? ImageId);

public static class TerminalImage
{
    private const string KittyPrefix = "\x1b_G";
    private const string Iterm2Prefix = "\x1b]1337;File=";
    private const int MaxHyperlinkUrlLength = 8192;

    private static TerminalCapabilities? _cachedCapabilities;
    private static CapabilityOverrides _capabilityOverrides = new();
    private static CellDimensions _cellDimensions = new(9, 18);

    private sealed record RegisteredKittyImageMetadata(int ImageId, int Columns, int Rows, int WidthPx, int HeightPx, int TransmissionGeneration);
    private static readonly Dictionary<int, RegisteredKittyImageMetadata> KittyMetadata = new();
    private static readonly List<int> KittyMetadataOrder = new();
    private static int _kittyTransmissionGeneration;
    private static int _maxKittyImageRows;

    public static CellDimensions GetCellDimensions() => _cellDimensions;
    public static void SetCellDimensions(CellDimensions dims) => _cellDimensions = dims;

    private static string? Env(IReadOnlyDictionary<string, string?>? env, string key)
    {
        if (env is not null) return env.TryGetValue(key, out var value) ? value : null;
        return Environment.GetEnvironmentVariable(key);
    }

    private static bool ProbeTmuxHyperlinks()
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = "tmux",
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                RedirectStandardInput = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            psi.ArgumentList.Add("display-message");
            psi.ArgumentList.Add("-p");
            psi.ArgumentList.Add("#{client_termfeatures}");
            using var proc = Process.Start(psi);
            if (proc is null) return false;
            if (!proc.WaitForExit(250))
            {
                try { proc.Kill(true); } catch { }
                return false;
            }
            var text = proc.StandardOutput.ReadToEnd();
            return text.Split(',').Select(x => x.Trim()).Contains("hyperlinks");
        }
        catch { return false; }
    }

    private static TerminalCapabilities DetectFromEnvironment(Func<bool> tmuxForwardsHyperlink, IReadOnlyDictionary<string, string?>? env, bool isWindows)
    {
        var termProgram = (Env(env, "TERM_PROGRAM") ?? "").ToLowerInvariant();
        var terminalEmulator = (Env(env, "TERMINAL_EMULATOR") ?? "").ToLowerInvariant();
        var term = (Env(env, "TERM") ?? "").ToLowerInvariant();
        var colorTerm = (Env(env, "COLORTERM") ?? "").ToLowerInvariant();
        var hasTrueColorHint = colorTerm is "truecolor" or "24bit" || term.EndsWith("-direct");

        if (!string.IsNullOrEmpty(Env(env, "TMUX")) || term.StartsWith("tmux"))
            return new TerminalCapabilities { Images = null, TrueColor = hasTrueColorHint, Hyperlinks = tmuxForwardsHyperlink() };
        if (term.StartsWith("screen"))
            return new TerminalCapabilities { Images = null, TrueColor = term.EndsWith("-direct"), Hyperlinks = false };
        if (termProgram == "herdr")
            return new TerminalCapabilities { Images = "kitty", TrueColor = hasTrueColorHint, Hyperlinks = true };
        if (termProgram == "rex")
            return new TerminalCapabilities { Images = "kitty", TrueColor = true, Hyperlinks = true };
        if (termProgram == "orca" && Env(env, "ORCA_IMAGE_PROTOCOL") == "kitty")
            return new TerminalCapabilities { Images = "kitty", TrueColor = true, Hyperlinks = true };
        if (!string.IsNullOrEmpty(Env(env, "KITTY_WINDOW_ID")) || termProgram == "kitty")
            return new TerminalCapabilities { Images = "kitty", TrueColor = true, Hyperlinks = true };
        if (termProgram == "ghostty" || term.Contains("ghostty") || !string.IsNullOrEmpty(Env(env, "GHOSTTY_RESOURCES_DIR")))
            return new TerminalCapabilities { Images = "kitty", TrueColor = true, Hyperlinks = true };
        if (!string.IsNullOrEmpty(Env(env, "WEZTERM_PANE")) || termProgram == "wezterm")
            return new TerminalCapabilities { Images = "kitty", TrueColor = true, Hyperlinks = true };
        if (termProgram == "warpterminal" || !string.IsNullOrEmpty(Env(env, "WARP_SESSION_ID")) || !string.IsNullOrEmpty(Env(env, "WARP_TERMINAL_SESSION_UUID")))
            return new TerminalCapabilities { Images = "kitty", TrueColor = true, Hyperlinks = true };
        if (!string.IsNullOrEmpty(Env(env, "ITERM_SESSION_ID")) || termProgram == "iterm.app")
            return new TerminalCapabilities { Images = "iterm2", TrueColor = true, Hyperlinks = true };
        if (!string.IsNullOrEmpty(Env(env, "WT_SESSION")))
            return new TerminalCapabilities { Images = null, TrueColor = true, Hyperlinks = true };
        var isAlacritty = termProgram == "alacritty" || term.StartsWith("alacritty") || !string.IsNullOrEmpty(Env(env, "ALACRITTY_WINDOW_ID"));
        if (isAlacritty || termProgram == "vscode" || termProgram == "zed")
            return new TerminalCapabilities { Images = null, TrueColor = true, Hyperlinks = true };
        if (terminalEmulator == "jetbrains-jediterm")
            return new TerminalCapabilities { Images = null, TrueColor = true, Hyperlinks = false };
        if (isWindows)
            return new TerminalCapabilities { Images = null, TrueColor = true, Hyperlinks = false };
        return new TerminalCapabilities { Images = null, TrueColor = hasTrueColorHint, Hyperlinks = false };
    }

    private static bool? ParseBooleanOverride(string? value) =>
        value == "1" ? true : value == "0" ? false : null;

    public static TerminalCapabilities DetectCapabilities(
        Func<bool>? tmuxForwardsHyperlink = null, IReadOnlyDictionary<string, string?>? env = null, bool? isWindows = null)
    {
        var envDict = env;
        var hyperlinksOverride = ParseBooleanOverride(Env(envDict, "PI_HYPERLINKS"));
        var hyperlinkProbe = hyperlinksOverride is not null
            ? () => hyperlinksOverride.Value
            : tmuxForwardsHyperlink ?? ProbeTmuxHyperlinks;
        var detected = DetectFromEnvironment(hyperlinkProbe, envDict, isWindows ?? OperatingSystem.IsWindows());
        var imageProtocol = Env(envDict, "PI_IMAGE_PROTOCOL")?.ToLowerInvariant();
        var images = imageProtocol switch
        {
            "kitty" => "kitty",
            "iterm2" => "iterm2",
            "none" or "0" => null,
            _ => "\0unset",
        };
        var trueColor = ParseBooleanOverride(Env(envDict, "PI_TRUE_COLOR"));
        if (images != "\0unset") detected.Images = images;
        if (trueColor is not null) detected.TrueColor = trueColor.Value;
        if (hyperlinksOverride is not null) detected.Hyperlinks = hyperlinksOverride.Value;
        return detected;
    }

    public static TerminalCapabilities GetCapabilities()
    {
        if (_cachedCapabilities is null)
        {
            var hyperlinks = _capabilityOverrides.HyperlinksSet ? _capabilityOverrides.Hyperlinks : null;
            var detected = DetectCapabilities(hyperlinks is null ? null : () => hyperlinks.Value);
            if (_capabilityOverrides.ImagesSet) detected.Images = _capabilityOverrides.Images;
            if (_capabilityOverrides.TrueColor is not null) detected.TrueColor = _capabilityOverrides.TrueColor.Value;
            if (_capabilityOverrides.HyperlinksSet) detected.Hyperlinks = _capabilityOverrides.Hyperlinks ?? false;
            _cachedCapabilities = detected;
        }
        return new TerminalCapabilities
        {
            Images = _cachedCapabilities.Images,
            TrueColor = _cachedCapabilities.TrueColor,
            Hyperlinks = _cachedCapabilities.Hyperlinks,
        };
    }

    public static string GetTerminalColorMode(TerminalCapabilities? capabilities = null) =>
        (capabilities ?? GetCapabilities()).TrueColor ? "truecolor" : "256color";

    public static void ResetCapabilitiesCache() => _cachedCapabilities = null;

    public static void SetCapabilityOverrides(CapabilityOverrides overrides)
    {
        if (_capabilityOverrides.Images == overrides.Images &&
            _capabilityOverrides.ImagesSet == overrides.ImagesSet &&
            _capabilityOverrides.TrueColor == overrides.TrueColor &&
            _capabilityOverrides.Hyperlinks == overrides.Hyperlinks &&
            _capabilityOverrides.HyperlinksSet == overrides.HyperlinksSet) return;
        _capabilityOverrides = new CapabilityOverrides
        {
            Images = overrides.Images,
            ImagesSet = overrides.ImagesSet,
            TrueColor = overrides.TrueColor,
            Hyperlinks = overrides.Hyperlinks,
            HyperlinksSet = overrides.HyperlinksSet,
        };
        _cachedCapabilities = null;
    }

    public static void SetCapabilities(TerminalCapabilities caps)
    {
        _cachedCapabilities = new TerminalCapabilities { Images = caps.Images, TrueColor = caps.TrueColor, Hyperlinks = caps.Hyperlinks };
    }

    public static bool IsImageLine(string line)
    {
        if (line.StartsWith(KittyPrefix, StringComparison.Ordinal) || line.StartsWith(Iterm2Prefix, StringComparison.Ordinal)) return true;
        return line.Contains(KittyPrefix, StringComparison.Ordinal) || line.Contains(Iterm2Prefix, StringComparison.Ordinal);
    }

    private static readonly Regex KittyLineRegex = new(@"^\x1b_G([^;]*);", RegexOptions.Compiled);
    private static readonly Regex Itterm2LineRegex = new(@"^[^\x1b]*\x1b\]1337;File=([^\x07]*)\x07", RegexOptions.Compiled);

    public static ImageLineExtent? GetImageLineExtent(string line)
    {
        var kittyStart = line.IndexOf(KittyPrefix, StringComparison.Ordinal);
        if (kittyStart >= 0)
        {
            var m = Regex.Match(line, @"\x1b_G([^;]*);");
            var controls = m.Success ? m.Groups[1].Value : "";
            var cMatch = Regex.Match(controls, @"(?:^|,)c=(\d+)(?:,|$)");
            int? explicitCols = cMatch.Success ? int.Parse(cMatch.Groups[1].Value) : null;
            int? columns;
            if (explicitCols is not null) columns = explicitCols;
            else
            {
                var reg = GetRegisteredKittyMetadataFromControls(controls);
                columns = reg?.Columns;
            }
            var startCol = VisibleWidth(line[..kittyStart]);
            var rows = GetKittyImagePlacementRows(line) ?? 1;
            return new ImageLineExtent(0, rows - 1, startCol, startCol + (columns ?? double.PositiveInfinity));
        }
        var itermStart = line.IndexOf(Iterm2Prefix, StringComparison.Ordinal);
        if (itermStart < 0) return null;
        var before = line[..itermStart];
        var moveUp = Regex.Match(before, @"\x1b\[(\d+)A$");
        var slice = line[itermStart..];
        var widthMatch = Regex.Match(slice, @"[;=]width=(\d+)[;:]");
        int? width = widthMatch.Success ? int.Parse(widthMatch.Groups[1].Value) : null;
        var startBefore = moveUp.Success ? before[..moveUp.Index] : before;
        var start = VisibleWidth(startBefore);
        return new ImageLineExtent(
            moveUp.Success ? -int.Parse(moveUp.Groups[1].Value) : 0,
            0,
            start,
            start + (width ?? double.PositiveInfinity));
    }

    private static string StripAnsi(string text) => Regex.Replace(text, @"\x1b\[[0-9;?]*[ -/]*[@-~]", "");
    private static int VisibleWidth(string text)
    {
        var stripped = StripAnsi(text);
        var width = 0;
        foreach (var rune in stripped.EnumerateRunes()) width += RuneWidth(rune);
        return width;
    }

    private static int RuneWidth(Rune rune)
    {
        var v = rune.Value;
        if (v == 0) return 0;
        if (v < 32 || (v >= 0x7f && v < 0xa0)) return 0;
        if (v >= 0x1100 && (v <= 0x115f || v == 0x2329 || v == 0x232a ||
            (v >= 0x2e80 && v <= 0xa4cf && v != 0x303f) || (v >= 0xac00 && v <= 0xd7a3) ||
            (v >= 0xf900 && v <= 0xfaff) || (v >= 0xfe10 && v <= 0xfe19) ||
            (v >= 0xfe30 && v <= 0xfe6f) || (v >= 0xff00 && v <= 0xff60) ||
            (v >= 0xffe0 && v <= 0xffe6) || (v >= 0x1f300 && v <= 0x1f64f) ||
            (v >= 0x1f900 && v <= 0x1f9ff) || (v >= 0x20000 && v <= 0x3fffd))) return 2;
        if (v >= 0x300 && v <= 0x36f || (v >= 0x1ab0 && v <= 0x1aff) || (v >= 0x1dc0 && v <= 0x1dff) ||
            (v >= 0x20d0 && v <= 0x20ff) || (v >= 0xfe20 && v <= 0xfe2f)) return 0;
        return 1;
    }

    public static string StripImageSequences(string line) =>
        Regex.Replace(Regex.Replace(line, @"\x1b_G[^\x1b]*\x1b\\", ""), @"(?:\x1b\[\d+A)?\x1b\]1337;File=[^\x07]*\x07", "");

    public static int AllocateImageId() => (int)Random.Shared.NextInt64(1, 0x7fffffffL + 1);

    public static string EncodeKitty(string base64Data, int? columns = null, int? rows = null, int? imageId = null, bool? moveCursor = null)
    {
        const int chunkSize = 4096;
        var parameters = new List<string> { "a=T", "f=100", "q=2" };
        if (moveCursor == false) parameters.Add("C=1");
        if (columns is not null and not 0) parameters.Add($"c={columns}");
        if (rows is not null and not 0) parameters.Add($"r={rows}");
        if (imageId is not null and not 0) parameters.Add($"i={imageId}");
        if (base64Data.Length <= chunkSize)
            return $"\x1b_G{string.Join(",", parameters)};{base64Data}\x1b\\";
        var chunks = new List<string>();
        var offset = 0;
        var isFirst = true;
        while (offset < base64Data.Length)
        {
            var chunk = base64Data.Substring(offset, Math.Min(chunkSize, base64Data.Length - offset));
            var isLast = offset + chunkSize >= base64Data.Length;
            if (isFirst)
            {
                chunks.Add($"\x1b_G{string.Join(",", parameters)},m=1;{chunk}\x1b\\");
                isFirst = false;
            }
            else if (isLast) chunks.Add($"\x1b_Gm=0;{chunk}\x1b\\");
            else chunks.Add($"\x1b_Gm=1;{chunk}\x1b\\");
            offset += chunkSize;
        }
        return string.Concat(chunks);
    }

    public static string DeleteKittyImage(int imageId) => $"\x1b_Ga=d,d=I,i={imageId},q=2\x1b\\";
    public static string DeleteAllKittyImages() => "\x1b_Ga=d,d=A,q=2\x1b\\";
    public static string DeleteAllKittyPlacements() => "\x1b_Ga=d,d=a,q=2\x1b\\";

    public static string EncodeITerm2(string base64Data, string? width = null, string? height = null, string? name = null, bool? preserveAspectRatio = null, bool? inline = null)
    {
        var parameters = new List<string>
        {
            $"inline={(inline != false ? 1 : 0)}",
            $"size={Convert.FromBase64String(base64Data).Length}",
        };
        if (width is not null) parameters.Add($"width={width}");
        if (height is not null) parameters.Add($"height={height}");
        if (!string.IsNullOrEmpty(name)) parameters.Add($"name={Convert.ToBase64String(Encoding.UTF8.GetBytes(name))}");
        if (preserveAspectRatio == false) parameters.Add("preserveAspectRatio=0");
        return $"\x1b]1337;File={string.Join(";", parameters)}:{base64Data}\x07";
    }

    public static void RegisterKittyImageMetadata(KittyImageMetadata metadata)
    {
        _kittyTransmissionGeneration += 1;
        _maxKittyImageRows = Math.Max(_maxKittyImageRows, metadata.Rows);
        if (KittyMetadata.ContainsKey(metadata.ImageId))
        {
            KittyMetadata.Remove(metadata.ImageId);
            KittyMetadataOrder.Remove(metadata.ImageId);
        }
        KittyMetadata[metadata.ImageId] = new RegisteredKittyImageMetadata(
            metadata.ImageId, metadata.Columns, metadata.Rows, metadata.WidthPx, metadata.HeightPx, _kittyTransmissionGeneration);
        KittyMetadataOrder.Add(metadata.ImageId);
        if (KittyMetadata.Count > 1000)
        {
            var oldest = KittyMetadataOrder[0];
            KittyMetadataOrder.RemoveAt(0);
            KittyMetadata.Remove(oldest);
        }
    }

    public static int GetMaxKittyImageRows() => _maxKittyImageRows;

    private static RegisteredKittyImageMetadata? GetRegisteredKittyMetadataFromControls(string controls)
    {
        var m = Regex.Match(controls, @"(?:^|,)i=(\d+)(?:,|$)");
        if (!m.Success) return null;
        return KittyMetadata.GetValueOrDefault(int.Parse(m.Groups[1].Value));
    }

    private static RegisteredKittyImageMetadata? GetRegisteredKittyMetadata(string line)
    {
        var m = Regex.Match(line, @"\x1b_G([^;]*);");
        return m.Success ? GetRegisteredKittyMetadataFromControls(m.Groups[1].Value) : null;
    }

    private static int? GetExplicitKittyRows(string controls)
    {
        var m = Regex.Match(controls, @"(?:^|,)r=(\d+)(?:,|$)");
        if (!m.Success) return null;
        var rows = int.Parse(m.Groups[1].Value);
        return rows > 0 ? rows : null;
    }

    public static KittyImageMetadata? GetKittyImageMetadata(string line)
    {
        var metadata = GetRegisteredKittyMetadata(line);
        return metadata is null ? null : new KittyImageMetadata(metadata.ImageId, metadata.Columns, metadata.Rows, metadata.WidthPx, metadata.HeightPx);
    }

    private static readonly HashSet<string> KittyPlacementControlKeys =
        new(["i", "p", "x", "y", "w", "h", "X", "Y", "c", "r", "C", "U", "z", "P", "Q", "H", "V"]);

    public static int? GetKittyImagePlacementRows(string line)
    {
        var m = Regex.Match(line, @"\x1b_G([^;]*);");
        if (!m.Success) return null;
        var controls = m.Groups[1].Value;
        return GetExplicitKittyRows(controls) ?? GetRegisteredKittyMetadataFromControls(controls)?.Rows;
    }

    public static KittyImagePlacement? GetKittyImagePlacement(string line)
    {
        var match = Regex.Match(line, @"\x1b_G([^;]*);");
        if (!match.Success) return null;
        var metadata = GetRegisteredKittyMetadataFromControls(match.Groups[1].Value);
        if (metadata is null) return null;
        var commandStart = match.Index;
        var commandControls = match.Groups[1].Value;
        int transmissionEnd;
        while (true)
        {
            var terminator = line.IndexOf("\x1b\\", commandStart + KittyPrefix.Length, StringComparison.Ordinal);
            if (terminator == -1) return null;
            transmissionEnd = terminator + 2;
            if (!Regex.IsMatch(commandControls, @"(?:^|,)m=1(?:,|$)")) break;
            commandStart = transmissionEnd;
            if (!line.AsSpan(commandStart).StartsWith(KittyPrefix, StringComparison.Ordinal)) return null;
            var controlsEnd = line.IndexOf(';', commandStart + KittyPrefix.Length);
            if (controlsEnd == -1) return null;
            commandControls = line[(commandStart + KittyPrefix.Length)..controlsEnd];
        }
        var controls = match.Groups[1].Value.Split(',').Where(c => KittyPlacementControlKeys.Contains(c.Split('=', 2)[0])).ToList();
        var sequence = $"\x1b_Ga=p,q=2,{string.Join(",", controls)}\x1b\\";
        return new KittyImagePlacement(
            metadata.ImageId,
            metadata.TransmissionGeneration,
            transmissionEnd - match.Index,
            (long)metadata.WidthPx * metadata.HeightPx * 4,
            GetExplicitKittyRows(match.Groups[1].Value) ?? metadata.Rows,
            sequence,
            $"{line[..match.Index]}{sequence}{line[transmissionEnd..]}");
    }

    public static string CropKittyImageLine(string line, int hiddenRows, int visibleRows)
    {
        var metadata = GetKittyImageMetadata(line);
        var match = Regex.Match(line, @"\x1b_G([^;]*);");
        if (metadata is null || !match.Success || hiddenRows < 0 || hiddenRows >= metadata.Rows || visibleRows <= 0) return line;
        var croppedRows = Math.Min(visibleRows, metadata.Rows - hiddenRows);
        if (hiddenRows == 0 && croppedRows == metadata.Rows) return line;
        var sourceY = (int)Math.Floor((double)metadata.HeightPx * hiddenRows / metadata.Rows);
        var sourceEnd = (int)Math.Ceiling((double)metadata.HeightPx * (hiddenRows + croppedRows) / metadata.Rows);
        var sourceHeight = Math.Max(1, Math.Min(metadata.HeightPx, sourceEnd) - sourceY);
        var controls = match.Groups[1].Value.Split(',').Where(c => !Regex.IsMatch(c, @"^[yhr]=")).ToList();
        controls.Add($"y={sourceY}");
        controls.Add($"h={sourceHeight}");
        controls.Add($"r={croppedRows}");
        return $"{line[..match.Index]}\x1b_G{string.Join(",", controls)};{line[(match.Index + match.Length)..]}";
    }

    private static int ChooseLessDistortedCellCount(int upperCount, double idealCount)
    {
        if (upperCount <= 1) return upperCount;
        var lowerCount = upperCount - 1;
        var upperDistortion = Math.Max(upperCount / idealCount, idealCount / upperCount);
        var lowerDistortion = Math.Max(lowerCount / idealCount, idealCount / lowerCount);
        return lowerDistortion < upperDistortion ? lowerCount : upperCount;
    }

    public static ImageCellSize CalculateImageCellSize(ImageDimensions imageDimensions, int maxWidthCells, int? maxHeightCells = null, CellDimensions? cellDimensions = null, bool optimizeAspectRatio = false)
    {
        var cells = cellDimensions ?? new CellDimensions(9, 18);
        var maxWidth = Math.Max(1, maxWidthCells);
        var maxHeight = maxHeightCells is null ? (int?)null : Math.Max(1, maxHeightCells.Value);
        var imageWidth = Math.Max(1, imageDimensions.WidthPx);
        var imageHeight = Math.Max(1, imageDimensions.HeightPx);
        var widthScale = (double)(maxWidth * cells.WidthPx) / imageWidth;
        var heightScale = maxHeight is null ? widthScale : (double)(maxHeight.Value * cells.HeightPx) / imageHeight;
        var scale = Math.Min(widthScale, heightScale);
        var scaledWidthPx = imageWidth * scale;
        var scaledHeightPx = imageHeight * scale;
        var columns = Math.Max(1, Math.Min(maxWidth, (int)Math.Ceiling(scaledWidthPx / cells.WidthPx)));
        var heightRows = scaledHeightPx / cells.HeightPx;
        var rows = Math.Max(1, (int)Math.Ceiling(heightRows));
        if (maxHeight is not null) rows = Math.Min(maxHeight.Value, rows);
        if (!optimizeAspectRatio) return new ImageCellSize(columns, rows);
        if (widthScale <= heightScale)
        {
            var idealRows = (double)columns * cells.WidthPx * imageHeight / (imageWidth * (double)cells.HeightPx);
            rows = ChooseLessDistortedCellCount(rows, idealRows);
        }
        else
        {
            var idealColumns = (double)rows * cells.HeightPx * imageWidth / (imageHeight * (double)cells.WidthPx);
            columns = ChooseLessDistortedCellCount(columns, idealColumns);
        }
        return new ImageCellSize(columns, rows);
    }

    public static int CalculateImageRows(ImageDimensions imageDimensions, int targetWidthCells, CellDimensions? cellDimensions = null) =>
        CalculateImageCellSize(imageDimensions, targetWidthCells, null, cellDimensions).Rows;

    public static ImageDimensions? GetPngDimensions(string base64Data)
    {
        try
        {
            var buffer = Convert.FromBase64String(base64Data);
            if (buffer.Length < 24) return null;
            if (buffer[0] != 0x89 || buffer[1] != 0x50 || buffer[2] != 0x4e || buffer[3] != 0x47) return null;
            var width = (int)((uint)buffer[16] << 24 | (uint)buffer[17] << 16 | (uint)buffer[18] << 8 | buffer[19]);
            var height = (int)((uint)buffer[20] << 24 | (uint)buffer[21] << 16 | (uint)buffer[22] << 8 | buffer[23]);
            return new ImageDimensions(width, height);
        }
        catch { return null; }
    }

    public static ImageDimensions? GetJpegDimensions(string base64Data)
    {
        try
        {
            var buffer = Convert.FromBase64String(base64Data);
            if (buffer.Length < 2 || buffer[0] != 0xff || buffer[1] != 0xd8) return null;
            var offset = 2;
            while (offset < buffer.Length - 9)
            {
                if (buffer[offset] != 0xff) { offset++; continue; }
                var marker = buffer[offset + 1];
                if (marker >= 0xc0 && marker <= 0xc2)
                {
                    var height = (buffer[offset + 5] << 8) | buffer[offset + 6];
                    var width = (buffer[offset + 7] << 8) | buffer[offset + 8];
                    return new ImageDimensions(width, height);
                }
                if (offset + 3 >= buffer.Length) return null;
                var length = (buffer[offset + 2] << 8) | buffer[offset + 3];
                if (length < 2) return null;
                offset += 2 + length;
            }
            return null;
        }
        catch { return null; }
    }

    public static ImageDimensions? GetGifDimensions(string base64Data)
    {
        try
        {
            var buffer = Convert.FromBase64String(base64Data);
            if (buffer.Length < 10) return null;
            var sig = Encoding.ASCII.GetString(buffer, 0, 6);
            if (sig != "GIF87a" && sig != "GIF89a") return null;
            var width = buffer[6] | (buffer[7] << 8);
            var height = buffer[8] | (buffer[9] << 8);
            return new ImageDimensions(width, height);
        }
        catch { return null; }
    }

    public static ImageDimensions? GetWebpDimensions(string base64Data)
    {
        try
        {
            var buffer = Convert.FromBase64String(base64Data);
            if (buffer.Length < 30) return null;
            var riff = Encoding.ASCII.GetString(buffer, 0, 4);
            var webp = Encoding.ASCII.GetString(buffer, 8, 4);
            if (riff != "RIFF" || webp != "WEBP") return null;
            var chunk = Encoding.ASCII.GetString(buffer, 12, 4);
            if (chunk == "VP8 ")
            {
                var width = (buffer[26] | (buffer[27] << 8)) & 0x3fff;
                var height = (buffer[28] | (buffer[29] << 8)) & 0x3fff;
                return new ImageDimensions(width, height);
            }
            if (chunk == "VP8L")
            {
                if (buffer.Length < 25) return null;
                uint bits = (uint)(buffer[21] | (buffer[22] << 8) | (buffer[23] << 16) | (buffer[24] << 24));
                var width = (int)(bits & 0x3fff) + 1;
                var height = (int)((bits >> 14) & 0x3fff) + 1;
                return new ImageDimensions(width, height);
            }
            if (chunk == "VP8X")
            {
                var width = (buffer[24] | (buffer[25] << 8) | (buffer[26] << 16)) + 1;
                var height = (buffer[27] | (buffer[28] << 8) | (buffer[29] << 16)) + 1;
                return new ImageDimensions(width, height);
            }
            return null;
        }
        catch { return null; }
    }

    public static ImageDimensions? GetImageDimensions(string base64Data, string mimeType) => mimeType switch
    {
        "image/png" => GetPngDimensions(base64Data),
        "image/jpeg" => GetJpegDimensions(base64Data),
        "image/gif" => GetGifDimensions(base64Data),
        "image/webp" => GetWebpDimensions(base64Data),
        _ => null,
    };

    public static ImageRenderResult? RenderImage(string base64Data, ImageDimensions imageDimensions, ImageRenderOptions? options = null)
    {
        options ??= new ImageRenderOptions();
        var caps = GetCapabilities();
        if (caps.Images is null) return null;
        var maxWidth = options.MaxWidthCells ?? 80;
        var size = CalculateImageCellSize(imageDimensions, maxWidth, options.MaxHeightCells, GetCellDimensions(), caps.Images == "kitty");
        if (caps.Images == "kitty")
        {
            if (options.ImageId is not null)
            {
                RegisterKittyImageMetadata(new KittyImageMetadata(options.ImageId.Value, size.Columns, size.Rows, imageDimensions.WidthPx, imageDimensions.HeightPx));
            }
            var sequence = EncodeKitty(base64Data, size.Columns, size.Rows, options.ImageId, options.MoveCursor);
            return new ImageRenderResult(sequence, size.Columns, size.Rows, options.ImageId);
        }
        if (caps.Images == "iterm2")
        {
            var sequence = EncodeITerm2(base64Data, size.Columns.ToString(), "auto", null, options.PreserveAspectRatio ?? true, null);
            return new ImageRenderResult(sequence, size.Columns, size.Rows, null);
        }
        return null;
    }

    public static string Hyperlink(string text, string url)
    {
        if (url.Length > MaxHyperlinkUrlLength) return text;
        return $"\x1b]8;;{url}\x1b\\{text}\x1b]8;;\x1b\\";
    }

    private static string ShortenImagePath(string filename)
    {
        var home = PiPaths.HomeDirectory;
        if (!string.IsNullOrEmpty(home) && (filename == home || filename.StartsWith(home + "/", StringComparison.Ordinal) || filename.StartsWith(home + "\\", StringComparison.Ordinal)))
            return "~" + filename[home.Length..];
        return filename;
    }

    public static string ImageFallback(string mimeType, ImageDimensions? dimensions = null, string? filename = null)
    {
        var parts = new List<string>();
        if (!string.IsNullOrEmpty(filename))
        {
            var display = ShortenImagePath(filename);
            if (GetCapabilities().Hyperlinks && Path.IsPathRooted(filename))
            {
                var uri = new Uri(Path.GetFullPath(filename)).AbsoluteUri;
                parts.Add(Hyperlink(display, uri));
            }
            else parts.Add(display);
        }
        parts.Add($"[{mimeType}]");
        if (dimensions is not null) parts.Add($"{dimensions.WidthPx}x{dimensions.HeightPx}");
        return $"[Image: {string.Join(" ", parts)}]";
    }
}

public sealed record KeyboardProtocolNegotiationSequence(string Type, int Flags = 0);

public static class TerminalHelpers
{
    public const int DesiredKittyKeyboardProtocolFlags = 7;
    public const string KittyKeyboardProtocolQuery = "\x1b[>7u\x1b[?u";
    public const string DeviceAttributesQuery = "\x1b[c";
    public const string NativeShiftEnterSequence = "\x1b[13;2u";
    public const int DefaultEscapeTimeoutMs = 10;
    public const int DefaultSshEscapeTimeoutMs = 100;

    public static KeyboardProtocolNegotiationSequence? ParseKeyboardProtocolNegotiationSequence(string sequence)
    {
        var kitty = Regex.Match(sequence, @"^\x1b\[\?(\d+)u$");
        if (kitty.Success)
            return new KeyboardProtocolNegotiationSequence("kitty-flags", int.Parse(kitty.Groups[1].Value));
        if (Regex.IsMatch(sequence, @"^\x1b\[\?[\d;]*c$"))
            return new KeyboardProtocolNegotiationSequence("device-attributes");
        return null;
    }

    public static bool IsKeyboardProtocolNegotiationSequencePrefix(string sequence) =>
        sequence == "\x1b[" || Regex.IsMatch(sequence, @"^\x1b\[\?[\d;]*$");

    public static bool IsAppleTerminalSession(string? platform = null, IReadOnlyDictionary<string, string?>? env = null)
    {
        var p = platform ?? (OperatingSystem.IsMacOS() ? "darwin" : OperatingSystem.IsWindows() ? "win32" : "linux");
        var termProgram = env is not null ? (env.TryGetValue("TERM_PROGRAM", out var v) ? v : null) : Environment.GetEnvironmentVariable("TERM_PROGRAM");
        return p == "darwin" && termProgram == "Apple_Terminal";
    }

    public static string NormalizeNativeShiftEnterInput(string data, bool shouldDetectNativeShiftEnter, bool isShiftPressed)
    {
        if (shouldDetectNativeShiftEnter && (data == "\r" || data == "\x1b\r") && isShiftPressed)
            return NativeShiftEnterSequence;
        return data;
    }

    public static string NormalizeAppleTerminalInput(string data, bool isAppleTerminal, bool isShiftPressed) =>
        NormalizeNativeShiftEnterInput(data, isAppleTerminal, isShiftPressed);

    public static int ResolveEscapeTimeoutMs(IReadOnlyDictionary<string, string?>? env = null)
    {
        string? Get(string key) => env is not null ? (env.TryGetValue(key, out var v) ? v : null) : Environment.GetEnvironmentVariable(key);
        var configuredRaw = Get("PI_TUI_ESC_TIMEOUT");
        if (!string.IsNullOrEmpty(configuredRaw) && double.TryParse(configuredRaw, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var configured) && double.IsFinite(configured) && configured > 0)
            return (int)configured;
        if (!string.IsNullOrEmpty(Get("SSH_CONNECTION")) || !string.IsNullOrEmpty(Get("SSH_TTY")))
            return DefaultSshEscapeTimeoutMs;
        return DefaultEscapeTimeoutMs;
    }
}
