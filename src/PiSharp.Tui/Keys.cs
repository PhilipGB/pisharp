using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using PiSharp.Core.Config;

namespace PiSharp.Tui;

public static class TuiKeyParser
{
    public static bool KittyProtocolActive { get; set; }

    private sealed record ParsedKey(string Key, bool Ctrl, bool Shift, bool Alt, bool Super);

    private static ParsedKey? ParseKeyId(string keyId)
    {
        var key = keyId.ToLowerInvariant();
        var mods = new HashSet<string>();
        while (true)
        {
            var matched = false;
            foreach (var m in new[] { "ctrl", "shift", "alt", "super" })
            {
                if (key.StartsWith(m + "+", StringComparison.Ordinal))
                {
                    if (!mods.Add(m)) return null;
                    key = key[(m.Length + 1)..];
                    matched = true;
                    break;
                }
            }
            if (!matched) break;
        }
        if (key.Length == 0 || (key.Contains('+') && key != "+")) return null;
        return new ParsedKey(key, mods.Contains("ctrl"), mods.Contains("shift"), mods.Contains("alt"), mods.Contains("super"));
    }

    private static int ModifierValue(bool ctrl, bool shift, bool alt, bool super)
    {
        var m = 0;
        if (shift) m |= 1;
        if (alt) m |= 2;
        if (ctrl) m |= 4;
        if (super) m |= 8;
        return m;
    }

    private sealed record KittySeq(int Codepoint, int Modifier, int EventType);

    private static KittySeq? ParseKitty(string data)
    {
        var m = Regex.Match(data, @"^\x1b\[(\d+)(?::(\d*))?(?::(\d+))?(?:;(\d+))?(?::(\d+))?u$");
        if (m.Success)
        {
            var cp = int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture);
            var mod = m.Groups[4].Success ? int.Parse(m.Groups[4].Value, CultureInfo.InvariantCulture) - 1 : 0;
            var ev = m.Groups[5].Success ? int.Parse(m.Groups[5].Value, CultureInfo.InvariantCulture) : 1;
            return new KittySeq(cp, mod, ev == 3 ? 3 : ev == 2 ? 2 : 1);
        }
        m = Regex.Match(data, @"^\x1b\[1;(\d+)(?::(\d+))?([ABCD])$");
        if (m.Success)
        {
            var mod = int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture) - 1;
            var cp = m.Groups[3].Value switch { "A" => -1, "B" => -2, "C" => -3, _ => -4 };
            return new KittySeq(cp, mod, 1);
        }
        m = Regex.Match(data, @"^\x1b\[(\d+)(?:;(\d+))?(?::(\d+))?~$");
        if (m.Success)
        {
            var num = int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture);
            var mod = m.Groups[2].Success ? int.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture) - 1 : 0;
            var codes = new Dictionary<int, int>
            {
                [2] = -11, [3] = -10, [5] = -12, [6] = -13, [7] = -14, [8] = -15,
                [11] = -21, [12] = -22, [13] = -23, [14] = -24, [15] = -25, [17] = -26, [18] = -27,
                [19] = -28, [20] = -29, [21] = -30, [23] = -31, [24] = -32,
            };
            if (codes.TryGetValue(num, out var cp)) return new KittySeq(cp, mod, 1);
        }
        m = Regex.Match(data, @"^\x1b\[1;(\d+)(?::(\d+))?([HF])$");
        if (m.Success)
        {
            var mod = int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture) - 1;
            return new KittySeq(m.Groups[3].Value == "H" ? -14 : -15, mod, 1);
        }
        m = Regex.Match(data, @"^\x1b\[(?:1;(\d+)(?::(\d+))?)?([PQS])$");
        if (m.Success)
        {
            var mod = m.Groups[1].Success ? int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture) - 1 : 0;
            var cp = m.Groups[3].Value switch { "P" => -21, "Q" => -22, _ => -24 };
            return new KittySeq(cp, mod, 1);
        }
        return null;
    }

    private static bool MatchesKitty(string data, int expectedCp, int expectedMod)
    {
        var p = ParseKitty(data);
        if (p is null) return false;
        var cp = p.Codepoint;
        // shifted letter identity normalization
        if (cp >= 65 && cp <= 90 && (p.Modifier & 1) != 0) cp = cp + 32;
        var ecp = expectedCp;
        if (ecp >= 65 && ecp <= 90 && (expectedMod & 1) != 0) ecp = ecp + 32;
        return (p.Modifier & ~192) == (expectedMod & ~192) && cp == ecp;
    }

    private static (int Codepoint, int Modifier)? ParseModifyOtherKeys(string data)
    {
        var m = Regex.Match(data, @"^\x1b\[27;(\d+);(\d+)~$");
        if (!m.Success) return null;
        return (int.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture), int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture) - 1);
    }

    private static bool MatchesModifyOtherKeys(string data, int expectedCp, int expectedMod)
    {
        var p = ParseModifyOtherKeys(data);
        if (p is null) return false;
        var (cp, mod) = p.Value;
        if (cp == expectedCp && mod == expectedMod) return true;
        return false;
    }

    private static readonly Dictionary<string, string[]> Legacy = new()
    {
        ["up"] = new[] { "\x1b[A", "\x1bOA" },
        ["down"] = new[] { "\x1b[B", "\x1bOB" },
        ["right"] = new[] { "\x1b[C", "\x1bOC" },
        ["left"] = new[] { "\x1b[D", "\x1bOD" },
        ["home"] = new[] { "\x1b[H", "\x1bOH", "\x1b[1~", "\x1b[7~" },
        ["end"] = new[] { "\x1b[F", "\x1bOF", "\x1b[4~", "\x1b[8~" },
        ["insert"] = new[] { "\x1b[2~" },
        ["delete"] = new[] { "\x1b[3~" },
        ["pageup"] = new[] { "\x1b[5~", "\x1b[[5~" },
        ["pagedown"] = new[] { "\x1b[6~", "\x1b[[6~" },
        ["clear"] = new[] { "\x1b[E", "\x1bOE" },
        ["f1"] = new[] { "\x1bOP", "\x1b[11~", "\x1b[[A" },
        ["f2"] = new[] { "\x1bOQ", "\x1b[12~", "\x1b[[B" },
        ["f3"] = new[] { "\x1bOR", "\x1b[13~", "\x1b[[C" },
        ["f4"] = new[] { "\x1bOS", "\x1b[14~", "\x1b[[D" },
        ["f5"] = new[] { "\x1b[15~", "\x1b[[E" },
        ["f6"] = new[] { "\x1b[17~" }, ["f7"] = new[] { "\x1b[18~" }, ["f8"] = new[] { "\x1b[19~" },
        ["f9"] = new[] { "\x1b[20~" }, ["f10"] = new[] { "\x1b[21~" }, ["f11"] = new[] { "\x1b[23~" }, ["f12"] = new[] { "\x1b[24~" },
    };

    private static readonly Dictionary<string, int> Functional = new()
    {
        ["delete"] = -10, ["insert"] = -11, ["pageup"] = -12, ["pagedown"] = -13, ["home"] = -14, ["end"] = -15,
        ["f1"] = -21, ["f2"] = -22, ["f3"] = -23, ["f4"] = -24, ["f5"] = -25, ["f6"] = -26, ["f7"] = -27,
        ["f8"] = -28, ["f9"] = -29, ["f10"] = -30, ["f11"] = -31, ["f12"] = -32,
    };

    private static readonly Dictionary<string, int> Arrows = new() { ["up"] = -1, ["down"] = -2, ["right"] = -3, ["left"] = -4 };

    private static string? RawCtrlChar(string key)
    {
        var c = key.Length > 0 ? char.ToLowerInvariant(key[0]) : '\0';
        if ((c >= 'a' && c <= 'z') || c == '[' || c == '\\' || c == ']' || c == '_') return ((char)(c & 0x1f)).ToString();
        if (c == '-') return "\x1f";
        return null;
    }

    public static bool MatchesKey(string data, string keyId)
    {
        var parsed = ParseKeyId(keyId);
        if (parsed is null) return false;
        var key = parsed.Key;
        var mod = ModifierValue(parsed.Ctrl, parsed.Shift, parsed.Alt, parsed.Super);
        const int shift = 1, alt = 2, ctrl = 4;

        switch (key)
        {
            case "escape":
            case "esc":
                if (mod != 0) return false;
                return data == "\x1b" || MatchesKitty(data, 27, 0) || MatchesModifyOtherKeys(data, 27, 0);
            case "space":
                if (!KittyProtocolActive)
                {
                    if (mod == ctrl && data == "\x00") return true;
                    if (mod == alt && data == "\x1b ") return true;
                }
                if (mod == 0) return data == " " || MatchesKitty(data, 32, 0) || MatchesModifyOtherKeys(data, 32, 0);
                return MatchesKitty(data, 32, mod) || MatchesModifyOtherKeys(data, 32, mod);
            case "tab":
                if (mod == shift) return data == "\x1b[Z" || MatchesKitty(data, 9, shift) || MatchesModifyOtherKeys(data, 9, shift);
                if (mod == 0) return data == "\t" || MatchesKitty(data, 9, 0);
                return MatchesKitty(data, 9, mod) || MatchesModifyOtherKeys(data, 9, mod);
            case "enter":
            case "return":
                if (mod == shift)
                {
                    if (MatchesKitty(data, 13, shift) || MatchesKitty(data, 57414, shift)) return true;
                    if (MatchesModifyOtherKeys(data, 13, shift)) return true;
                    if (KittyProtocolActive) return data == "\x1b\r" || data == "\n";
                    return false;
                }
                if (mod == alt)
                {
                    if (MatchesKitty(data, 13, alt) || MatchesKitty(data, 57414, alt)) return true;
                    if (MatchesModifyOtherKeys(data, 13, alt)) return true;
                    if (!KittyProtocolActive) return data == "\x1b\r";
                    return false;
                }
                if (mod == 0)
                    return data == "\r" || (!KittyProtocolActive && data == "\n") || data == "\x1bOM" || MatchesKitty(data, 13, 0) || MatchesKitty(data, 57414, 0);
                return MatchesKitty(data, 13, mod) || MatchesKitty(data, 57414, mod) || MatchesModifyOtherKeys(data, 13, mod);
            case "backspace":
                if (mod == alt)
                {
                    if (data == "\x1b\x7f" || data == "\x1b\b") return true;
                    return MatchesKitty(data, 127, alt) || MatchesModifyOtherKeys(data, 127, alt);
                }
                if (mod == ctrl)
                {
                    if (data == "\x08" && Environment.GetEnvironmentVariable("WT_SESSION") is not null) return true;
                    return MatchesKitty(data, 127, ctrl) || MatchesModifyOtherKeys(data, 127, ctrl);
                }
                if (mod == 0) return data == "\x7f" || (data == "\x08" && Environment.GetEnvironmentVariable("WT_SESSION") is null) || MatchesKitty(data, 127, 0) || MatchesModifyOtherKeys(data, 127, 0);
                return MatchesKitty(data, 127, mod) || MatchesModifyOtherKeys(data, 127, mod);
            case "up":
            case "down":
            case "left":
            case "right":
                if (mod == alt && key == "up") return data == "\x1bp" || MatchesKitty(data, -1, alt);
                if (mod == alt && key == "down") return data == "\x1bn" || MatchesKitty(data, -2, alt);
                if (mod == alt && key == "left") return data == "\x1b[1;3D" || (!KittyProtocolActive && data == "\x1bB") || data == "\x1bb" || MatchesKitty(data, -4, alt);
                if (mod == alt && key == "right") return data == "\x1b[1;3C" || (!KittyProtocolActive && data == "\x1bF") || data == "\x1bf" || MatchesKitty(data, -3, alt);
                if (mod == ctrl && key == "left") return data == "\x1b[1;5D" || MatchesKitty(data, -4, ctrl);
                if (mod == ctrl && key == "right") return data == "\x1b[1;5C" || MatchesKitty(data, -3, ctrl);
                if (mod == 0)
                {
                    if (Legacy.TryGetValue(key, out var seqs) && seqs.Contains(data)) return true;
                    return MatchesKitty(data, Arrows[key], 0);
                }
                return MatchesKitty(data, Arrows[key], mod);
            case "delete":
            case "insert":
            case "home":
            case "end":
            case "pageup":
            case "pagedown":
            case "clear":
            case "f1": case "f2": case "f3": case "f4": case "f5": case "f6":
            case "f7": case "f8": case "f9": case "f10": case "f11": case "f12":
                if (mod == 0 && Legacy.TryGetValue(key, out var seq2) && seq2.Contains(data)) return true;
                if (Functional.TryGetValue(key, out var fcp) && MatchesKitty(data, fcp, mod)) return true;
                return false;
        }

        if (key.Length == 1)
        {
            var cp = key[0];
            var rawCtrl = RawCtrlChar(key);
            var isLetter = key[0] >= 'a' && key[0] <= 'z';
            if (mod == ctrl + alt && !KittyProtocolActive && rawCtrl is not null && data == "\x1b" + rawCtrl) return true;
            if (mod == alt && !KittyProtocolActive && data == "\x1b" + key) return true;
            if (mod == ctrl)
            {
                if (rawCtrl is not null && data == rawCtrl) return true;
                return MatchesKitty(data, cp, ctrl) || MatchesModifyOtherKeys(data, cp, ctrl);
            }
            if (mod == shift + ctrl) return MatchesKitty(data, cp, shift + ctrl) || MatchesModifyOtherKeys(data, cp, shift + ctrl);
            if (mod == shift)
            {
                if (isLetter && data == key.ToUpperInvariant()) return true;
                return MatchesKitty(data, cp, shift) || MatchesModifyOtherKeys(data, cp, shift);
            }
            if (mod != 0) return MatchesKitty(data, cp, mod) || MatchesModifyOtherKeys(data, cp, mod);
            return data == key || MatchesKitty(data, cp, 0) || MatchesModifyOtherKeys(data, cp, 0);
        }
        return false;
    }

    public static string? DecodePrintableKey(string data)
    {
        var m = Regex.Match(data, @"^\x1b\[(\d+)(?::(\d+))?(?:;(\d+))?u$");
        if (!m.Success) return null;
        var cp = int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture);
        if (cp >= 0x20 && cp <= 0x7e) return ((char)cp).ToString();
        if (cp >= 0xa0 && cp <= 0x10ffff && Rune.IsValid(cp)) return char.ConvertFromUtf32(cp);
        return null;
    }

    public static bool IsKeyRelease(string data)
    {
        if (data.Contains("\x1b[200~")) return false;
        return data.Contains(":3u") || data.Contains(":3~") || data.Contains(":3A") || data.Contains(":3B") ||
               data.Contains(":3C") || data.Contains(":3D") || data.Contains(":3H") || data.Contains(":3F") ||
               data.Contains(":3P") || data.Contains(":3Q") || data.Contains(":3S");
    }
}

public static class TuiKeybindings
{
    private static KeybindingsManager _manager = new(Keybindings.Definitions());
    public static KeybindingsManager Current => _manager;
    public static void Set(KeybindingsManager manager) => _manager = manager;

    public static string[] GetKeys(string keybinding) => _manager.GetKeys(keybinding);

    public static bool Matches(string data, string keybinding)
    {
        foreach (var key in GetKeys(keybinding))
            if (TuiKeyParser.MatchesKey(data, key)) return true;
        return false;
    }

    public static int? GetSelectPageIndex(string data, int selectedIndex, int itemCount, int maxVisible)
    {
        if (Matches(data, "tui.select.pageUp")) return itemCount == 0 ? 0 : Math.Max(0, selectedIndex - maxVisible);
        if (Matches(data, "tui.select.pageDown")) return itemCount == 0 ? 0 : Math.Min(itemCount - 1, selectedIndex + maxVisible);
        return null;
    }
}
