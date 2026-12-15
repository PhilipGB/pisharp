using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace PiSharp.Core.Schema;

/// <summary>ECMAScript regular expression adapter used for schema pattern and format checks.</summary>
internal static class SchemaRegex
{
    private static readonly ConcurrentDictionary<string, Regex> Cache = new(StringComparer.Ordinal);

    public static Regex Compile(string source)
    {
        return Cache.GetOrAdd(source, static s =>
        {
            var translated = Translate(s);
            try
            {
                return new Regex(translated, RegexOptions.CultureInvariant);
            }
            catch
            {
                try
                {
                    return new Regex(s, RegexOptions.CultureInvariant);
                }
                catch (Exception ex)
                {
                    throw new InvalidOperationException(ex.Message, ex);
                }
            }
        });
    }

    public static bool IsValid(string source)
    {
        if (!ValidUFlagSyntax(source)) return false;
        try
        {
            _ = Compile(source);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static bool ValidUFlagSyntax(string source)
    {
        var inClass = false;
        for (var i = 0; i < source.Length; i++)
        {
            var c = source[i];
            if (c == '\\')
            {
                if (i + 1 >= source.Length) return false;
                var next = source[++i];
                if (char.IsAsciiLetter(next))
                {
                    if (!"bBcCdDfknpPrsStuvwxW".Contains(next)) return false;
                    if (next == 'c')
                    {
                        if (i + 1 >= source.Length || !char.IsAsciiLetter(source[i + 1])) return false;
                        i++;
                    }
                }
                continue;
            }
            if (!inClass && c == '[')
            {
                inClass = true;
                if (i + 1 < source.Length && source[i + 1] == '^' && i + 2 < source.Length && source[i + 2] == ']')
                {
                    i += 2;
                    inClass = false;
                    continue;
                }
                if (i + 1 < source.Length && source[i + 1] == ']')
                {
                    i += 1;
                    inClass = false;
                    continue;
                }
                continue;
            }
            if (inClass)
            {
                if (c == ']') inClass = false;
                continue;
            }
            if (c == '(' && i + 1 < source.Length && source[i + 1] == '?')
            {
                if (i + 2 >= source.Length) return false;
                var next = source[i + 2];
                if (next is ':' or '=' or '!') continue;
                if (next == '<')
                {
                    if (i + 3 < source.Length && source[i + 3] is '=' or '!') continue;
                    if (i + 3 >= source.Length || !(char.IsAsciiLetter(source[i + 3]) || source[i + 3] == '_')) return false;
                    continue;
                }
                return false;
            }
        }
        return true;
    }

    private static string Translate(string source)
    {
        var sb = new StringBuilder();
        var inClass = false;
        for (var i = 0; i < source.Length; i++)
        {
            var c = source[i];
            if (c == '\\')
            {
                if (i + 1 >= source.Length)
                {
                    sb.Append('\\');
                    break;
                }
                var next = source[++i];
                switch (next)
                {
                    case 'd':
                        sb.Append(inClass ? "0-9" : "[0-9]");
                        break;
                    case 'D':
                        sb.Append(inClass ? "\\D" : "[^0-9]");
                        break;
                    case 'w':
                        sb.Append(inClass ? "A-Za-z0-9_" : "[A-Za-z0-9_]");
                        break;
                    case 'W':
                        sb.Append(inClass ? "\\W" : "[^A-Za-z0-9_]");
                        break;
                    case 's':
                        sb.Append(inClass ? JsWhitespaceClass() : $"[{JsWhitespaceClass()}]");
                        break;
                    case 'S':
                        sb.Append(inClass ? "\\S" : $"[^{JsWhitespaceClass()}]");
                        break;
                    case 'p':
                    case 'P':
                    {
                        if (i + 1 < source.Length && source[i + 1] == '{')
                        {
                            var close = source.IndexOf('}', i + 2);
                            if (close > i + 2)
                            {
                                var name = source[(i + 2)..close];
                                i = close;
                                var mapped = MapProperty(name, next == 'P');
                                if (mapped is not null)
                                {
                                    sb.Append(mapped);
                                    break;
                                }
                                sb.Append('\\').Append(next).Append('{').Append(MapCategoryName(name)).Append('}');
                                break;
                            }
                        }
                        sb.Append('\\').Append(next);
                        break;
                    }
                    case 'u':
                    {
                        if (i + 1 < source.Length && source[i + 1] == '{')
                        {
                            var close = source.IndexOf('}', i + 2);
                            if (close > i + 2 &&
                                int.TryParse(source.AsSpan(i + 2, close - i - 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var cp))
                            {
                                i = close;
                                AppendCodePoint(sb, cp, inClass);
                                break;
                            }
                        }
                        sb.Append("\\u");
                        break;
                    }
                    case 'c':
                    {
                        if (i + 1 < source.Length && char.IsAsciiLetter(source[i + 1]))
                        {
                            var code = source[++i] % 32;
                            sb.Append("\\x").Append(code.ToString("x2", CultureInfo.InvariantCulture));
                            break;
                        }
                        sb.Append("\\c");
                        break;
                    }
                    case '/':
                        sb.Append('/');
                        break;
                    default:
                        sb.Append('\\').Append(next);
                        break;
                }
                continue;
            }
            if (!inClass)
            {
                if (c == '[')
                {
                    if (i + 2 < source.Length && source[i + 1] == '^' && source[i + 2] == ']')
                    {
                        sb.Append("[\\s\\S]");
                        i += 2;
                        continue;
                    }
                    if (i + 1 < source.Length && source[i + 1] == ']')
                    {
                        sb.Append("(?!)");
                        i += 1;
                        continue;
                    }
                    inClass = true;
                    sb.Append(c);
                    continue;
                }
                if (c == '.')
                {
                    sb.Append("[^\\n\\r\\u2028\\u2029]");
                    continue;
                }
                if (c == '^')
                {
                    sb.Append("\\A");
                    continue;
                }
                if (c == '$')
                {
                    sb.Append("\\z");
                    continue;
                }
                if (char.IsHighSurrogate(c) && i + 1 < source.Length && char.IsLowSurrogate(source[i + 1]))
                {
                    sb.Append("(?:").Append(c).Append(source[++i]).Append(')');
                    continue;
                }
                sb.Append(c);
            }
            else
            {
                if (c == ']')
                {
                    inClass = false;
                    sb.Append(c);
                    continue;
                }
                if (char.IsHighSurrogate(c) && i + 1 < source.Length && char.IsLowSurrogate(source[i + 1]))
                {
                    // Keep astral literals as a raw surrogate pair; .NET character classes do not combine pairs.
                    sb.Append(c).Append(source[++i]);
                    continue;
                }
                sb.Append(c);
            }
        }
        return sb.ToString();
    }

    private static string JsWhitespaceClass() =>
        " \\t\\r\\n\\v\\f\\u00a0\\u1680\\u2000-\\u200a\\u2028\\u2029\\u202f\\u205f\\u3000\\ufeff";

    private static void AppendCodePoint(StringBuilder sb, int cp, bool inClass)
    {
        if (cp <= 0xFFFF)
        {
            sb.Append("\\u").Append(cp.ToString("x4", CultureInfo.InvariantCulture));
            return;
        }
        var value = cp - 0x10000;
        var high = 0xD800 + (value >> 10);
        var low = 0xDC00 + (value & 0x3FF);
        if (inClass)
        {
            sb.Append("\\u").Append(high.ToString("x4", CultureInfo.InvariantCulture))
                .Append("\\u").Append(low.ToString("x4", CultureInfo.InvariantCulture));
        }
        else
        {
            sb.Append("(?:\\u").Append(high.ToString("x4", CultureInfo.InvariantCulture))
                .Append("\\u").Append(low.ToString("x4", CultureInfo.InvariantCulture)).Append(')');
        }
    }

    private static string MapCategoryName(string name)
    {
        return name switch
        {
            "Letter" => "L",
            "Lowercase_Letter" => "Ll",
            "Uppercase_Letter" => "Lu",
            "Titlecase_Letter" => "Lt",
            "Modifier_Letter" => "Lm",
            "Other_Letter" => "Lo",
            "Number" => "N",
            "Decimal_Number" => "Nd",
            "digit" => "Nd",
            "Letter_Number" => "Nl",
            "Other_Number" => "No",
            "Mark" => "M",
            "Nonspacing_Mark" => "Mn",
            "Spacing_Mark" => "Mc",
            "Enclosing_Mark" => "Me",
            "Punctuation" => "P",
            "Separator" => "Z",
            "Symbol" => "S",
            "Other" => "C",
            "ASCII" => "IsBasicLatin",
            _ => name,
        };
    }

    private static string? MapProperty(string name, bool negated)
    {
        // Common Unicode script names in regular expressions. .NET's category syntax does not support Script=.
        if (name.StartsWith("Script=", StringComparison.Ordinal))
        {
            var script = name[7..];
            var range = script switch
            {
                "Greek" => "\\u0370-\\u03FF\\u1F00-\\u1FFF",
                "Hebrew" => "\\u0590-\\u05FF",
                "Arabic" => "\\u0600-\\u06FF\\u0750-\\u077F\\u08A0-\\u08FF\\uFB50-\\uFDFF\\uFE70-\\uFEFF",
                _ => null,
            };
            if (range is not null) return $"[{(negated ? "^" : "")}{range}]";
        }
        return null;
    }
}
