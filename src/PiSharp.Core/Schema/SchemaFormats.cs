using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace PiSharp.Core.Schema;

/// <summary>Format checks of JSON Schema 2020-12 plus TypeBox's url and json-pointer-uri-fragment checks.</summary>
public static class SchemaFormats
{
    public static IReadOnlyDictionary<string, Func<string, bool>> All { get; } =
        new Dictionary<string, Func<string, bool>>(StringComparer.Ordinal)
        {
            ["date"] = IsDate,
            ["date-time"] = IsDateTime,
            ["duration"] = IsDuration,
            ["email"] = IsEmail,
            ["hostname"] = IsHostname,
            ["idn-email"] = IsIdnEmail,
            ["idn-hostname"] = IsIdnHostname,
            ["ipv4"] = IsIPv4,
            ["ipv6"] = IsIPv6,
            ["iri"] = IsIri,
            ["iri-reference"] = IsIriReference,
            ["json-pointer"] = IsJsonPointer,
            ["json-pointer-uri-fragment"] = IsJsonPointerUriFragment,
            ["regex"] = IsRegex,
            ["relative-json-pointer"] = IsRelativeJsonPointer,
            ["time"] = value => IsTime(value),
            ["uri"] = IsUri,
            ["uri-reference"] = IsUriReference,
            ["uri-template"] = IsUriTemplate,
            ["url"] = IsUrl,
            ["uuid"] = IsUuid,
        };

    private static readonly int[] Days = [0, 31, 28, 31, 30, 31, 30, 31, 31, 30, 31, 30, 31];
    private static readonly Regex DateRegex = new(@"^([0-9][0-9][0-9][0-9])-([0-9][0-9])-([0-9][0-9])\z", RegexOptions.CultureInvariant);
    private static readonly Regex TimeRegex = new(@"^([0-9][0-9]):([0-9][0-9]):([0-9][0-9])(?:\.([0-9]+))?(?:([Zz])|([+-])([0-9][0-9]):([0-9][0-9]))?\z", RegexOptions.CultureInvariant);
    private static readonly Regex DurationRegex = new(@"^P(([0-9]+Y([0-9]+M([0-9]+D)?)?|[0-9]+M([0-9]+D)?|[0-9]+D)(T([0-9]+H([0-9]+M([0-9]+S)?)?|[0-9]+M([0-9]+S)?|[0-9]+S))?|T([0-9]+H([0-9]+M([0-9]+S)?)?|[0-9]+M([0-9]+S)?|[0-9]+S)|[0-9]+W)\z", RegexOptions.CultureInvariant);
    private static readonly Regex EmailRegex = new(
        """^(?:[a-z0-9!#$%&'*+/=?^_`{|}~-]+(?:\.[a-z0-9!#$%&'*+/=?^_`{|}~-]+)*|"(?:[^"\\]|\\[\x20-\x7e])*")@(?:[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?(?:\.[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?)*|\[(?:IPv6:[a-f0-9:]+|(?:25[0-5]|2[0-4][0-9]|1[0-9]{2}|[1-9]?[0-9])(?:\.(?:25[0-5]|2[0-4][0-9]|1[0-9]{2}|[1-9]?[0-9])){3})\])$\z""",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex IdnEmailRegex = new(
        """^(?:[A-Za-z0-9!#$%&'*+/=?^_`{|}~\u0080-\uffff-]+(?:\.[A-Za-z0-9!#$%&'*+/=?^_`{|}~\u0080-\uffff-]+)*|"(?:[^"\\]|\\.)*")@[\p{L}\p{N}](?:[\p{L}\p{N}-]{0,62})(?<!-)(?:\.[\p{L}\p{N}](?:[\p{L}\p{N}-]{0,62})(?<!-))*$\z""",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex Ipv4Regex = new(@"^(?:(?:25[0-5]|2[0-4][0-9]|1[0-9][0-9]|[1-9]?[0-9])\.){3}(?:25[0-5]|2[0-4][0-9]|1[0-9][0-9]|[1-9]?[0-9])\z", RegexOptions.CultureInvariant);
    private static readonly Regex Ipv6Regex = new(
        """^(?:(?:(?:[0-9a-f]{1,4}:){6}|::(?:[0-9a-f]{1,4}:){5}|(?:[0-9a-f]{1,4})?::(?:[0-9a-f]{1,4}:){4}|(?:(?:[0-9a-f]{1,4}:)?[0-9a-f]{1,4})?::(?:[0-9a-f]{1,4}:){3}|(?:(?:[0-9a-f]{1,4}:){0,2}[0-9a-f]{1,4})?::(?:[0-9a-f]{1,4}:){2}|(?:(?:[0-9a-f]{1,4}:){0,3}[0-9a-f]{1,4})?::[0-9a-f]{1,4}:|(?:(?:[0-9a-f]{1,4}:){0,4}[0-9a-f]{1,4})?::)(?:[0-9a-f]{1,4}:[0-9a-f]{1,4}|(?:(?:25[0-5]|2[0-4][0-9]|1[0-9][0-9]|[1-9]?[0-9])\.){3}(?:25[0-5]|2[0-4][0-9]|1[0-9][0-9]|[1-9]?[0-9]))|(?:(?:[0-9a-f]{1,4}:){0,5}[0-9a-f]{1,4})?::[0-9a-f]{1,4}|(?:(?:[0-9a-f]{1,4}:){0,6}[0-9a-f]{1,4})?::)\z""",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex JsonPointerRegex = new(@"^(?:/(?:[^~/]|~0|~1)*)*\z", RegexOptions.CultureInvariant);
    private static readonly Regex JsonPointerUriFragmentRegex = new(@"^#(?:/(?:[a-z0-9_\-.!$&'()*+,;:=@]|%[0-9a-f]{2}|~0|~1)*)*\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex RelativeJsonPointerRegex = new(@"^(?:0|[1-9][0-9]*)(?:#|(?:/(?:[^~/]|~0|~1)*)*)\z", RegexOptions.CultureInvariant);
    private static readonly Regex UriTemplateRegex = new(
        """^(?:(?:[^\x00-\x20"<>%\\^`{|}\x7f]|%[0-9a-f]{2})|\{[+#./;?&=,!@|]?(?:[a-z0-9_]|%[0-9a-f]{2})+(?:\.(?:[a-z0-9_]|%[0-9a-f]{2})+)*(?::[1-9][0-9]{0,3}|\*)?(?:,(?:[a-z0-9_]|%[0-9a-f]{2})+(?:\.(?:[a-z0-9_]|%[0-9a-f]{2})+)*(?::[1-9][0-9]{0,3}|\*)?)*\})*\z""",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex UuidRegex = new(@"^[0-9a-f]{8}-(?:[0-9a-f]{4}-){3}[0-9a-f]{12}\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex InvalidIriReferenceChars = new(@"[\x00-\x20\x7f\\]|%(?![0-9a-fA-F]{2})", RegexOptions.CultureInvariant);
    private static readonly Regex MalformedScheme = new(@"^[a-zA-Z][a-zA-Z0-9+\-.]*//", RegexOptions.CultureInvariant);
    private static readonly Regex IpvFutureMatch = new(@"\[[vV][0-9a-fA-F]+\.[^\]]+\]", RegexOptions.CultureInvariant);
    private static readonly Regex InvalidIriChars = new(@"[\x00-\x20<>^`{|}\\]", RegexOptions.CultureInvariant);
    private static readonly Regex InvalidPercentEncoding = new(@"%(?![0-9a-fA-F]{2})", RegexOptions.CultureInvariant);
    private static readonly Regex UriRegex = new(
        """^[a-z][a-z0-9+\-.]*:(?://(?:(?:[-a-z0-9._~!$&'()*+,;=:]|%[0-9a-f]{2})*@)?(?:\[(?:(?:(?:[0-9a-f]{1,4}:){6}(?:[0-9a-f]{1,4}:[0-9a-f]{1,4}|(?:(?:25[0-5]|2[0-4][0-9]|1[0-9][0-9]|[1-9]?[0-9])\.){3}(?:25[0-5]|2[0-4][0-9]|1[0-9][0-9]|[1-9]?[0-9]))|::(?:[0-9a-f]{1,4}:){5}(?:[0-9a-f]{1,4}:[0-9a-f]{1,4}|(?:(?:25[0-5]|2[0-4][0-9]|1[0-9][0-9]|[1-9]?[0-9])\.){3}(?:25[0-5]|2[0-4][0-9]|1[0-9][0-9]|[1-9]?[0-9]))|(?:[0-9a-f]{1,4})?::(?:[0-9a-f]{1,4}:){4}(?:[0-9a-f]{1,4}:[0-9a-f]{1,4}|(?:(?:25[0-5]|2[0-4][0-9]|1[0-9][0-9]|[1-9]?[0-9])\.){3}(?:25[0-5]|2[0-4][0-9]|1[0-9][0-9]|[1-9]?[0-9]))|(?:(?:[0-9a-f]{1,4}:){0,1}[0-9a-f]{1,4})?::(?:[0-9a-f]{1,4}:){3}(?:[0-9a-f]{1,4}:[0-9a-f]{1,4}|(?:(?:25[0-5]|2[0-4][0-9]|1[0-9][0-9]|[1-9]?[0-9])\.){3}(?:25[0-5]|2[0-4][0-9]|1[0-9][0-9]|[1-9]?[0-9]))|(?:(?:[0-9a-f]{1,4}:){0,2}[0-9a-f]{1,4})?::(?:[0-9a-f]{1,4}:){2}(?:[0-9a-f]{1,4}:[0-9a-f]{1,4}|(?:(?:25[0-5]|2[0-4][0-9]|1[0-9][0-9]|[1-9]?[0-9])\.){3}(?:25[0-5]|2[0-4][0-9]|1[0-9][0-9]|[1-9]?[0-9]))|(?:(?:[0-9a-f]{1,4}:){0,3}[0-9a-f]{1,4})?::[0-9a-f]{1,4}:(?:[0-9a-f]{1,4}:[0-9a-f]{1,4}|(?:(?:25[0-5]|2[0-4][0-9]|1[0-9][0-9]|[1-9]?[0-9])\.){3}(?:25[0-5]|2[0-4][0-9]|1[0-9][0-9]|[1-9]?[0-9]))|(?:(?:[0-9a-f]{1,4}:){0,4}[0-9a-f]{1,4})?::(?:[0-9a-f]{1,4}:[0-9a-f]{1,4}|(?:(?:25[0-5]|2[0-4][0-9]|1[0-9][0-9]|[1-9]?[0-9])\.){3}(?:25[0-5]|2[0-4][0-9]|1[0-9][0-9]|[1-9]?[0-9]))|(?:(?:[0-9a-f]{1,4}:){0,5}[0-9a-f]{1,4})?::[0-9a-f]{1,4}|(?:(?:[0-9a-f]{1,4}:){0,6}[0-9a-f]{1,4})?::)|v[0-9a-f]+\.[-a-z0-9._~!$&'()*+,;=:]+)\]|(?:(?:25[0-5]|2[0-4][0-9]|1[0-9][0-9]|[1-9]?[0-9])\.){3}(?:25[0-5]|2[0-4][0-9]|1[0-9][0-9]|[1-9]?[0-9])|(?:[-a-z0-9._~!$&'()*+,;=]|%[0-9a-f]{2})*)(?::[0-9]*)?(?:/(?:[-a-z0-9._~!$&'()*+,;=:@]|%[0-9a-f]{2})*)*|/(?:(?:[-a-z0-9._~!$&'()*+,;=:@]|%[0-9a-f]{2})+(?:/(?:[-a-z0-9._~!$&'()*+,;=:@]|%[0-9a-f]{2})*)*)?|(?:[-a-z0-9._~!$&'()*+,;=:@]|%[0-9a-f]{2})+(?:/(?:[-a-z0-9._~!$&'()*+,;=:@]|%[0-9a-f]{2})*)*)?(?:\?(?:[-a-z0-9._~!$&'()*+,;=:@/?]|%[0-9a-f]{2})*)?(?:#(?:[-a-z0-9._~!$&'()*+,;=:@/?]|%[0-9a-f]{2})*)?$\z""",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex UriReferenceRegex = new(
        """^(?:[a-z][a-z0-9+\-.]*:(?://(?:(?:[-a-z0-9._~!$&'()*+,;=:]|%[0-9a-f]{2})*@)?(?:\[(?:(?:(?:[0-9a-f]{1,4}:){6}(?:[0-9a-f]{1,4}:[0-9a-f]{1,4}|(?:(?:25[0-5]|2[0-4][0-9]|1[0-9][0-9]|[1-9]?[0-9])\.){3}(?:25[0-5]|2[0-4][0-9]|1[0-9][0-9]|[1-9]?[0-9]))|::(?:[0-9a-f]{1,4}:){5}(?:[0-9a-f]{1,4}:[0-9a-f]{1,4}|(?:(?:25[0-5]|2[0-4][0-9]|1[0-9][0-9]|[1-9]?[0-9])\.){3}(?:25[0-5]|2[0-4][0-9]|1[0-9][0-9]|[1-9]?[0-9]))|(?:[0-9a-f]{1,4})?::(?:[0-9a-f]{1,4}:){4}(?:[0-9a-f]{1,4}:[0-9a-f]{1,4}|(?:(?:25[0-5]|2[0-4][0-9]|1[0-9][0-9]|[1-9]?[0-9])\.){3}(?:25[0-5]|2[0-4][0-9]|1[0-9][0-9]|[1-9]?[0-9]))|(?:(?:[0-9a-f]{1,4}:){0,1}[0-9a-f]{1,4})?::(?:[0-9a-f]{1,4}:){3}(?:[0-9a-f]{1,4}:[0-9a-f]{1,4}|(?:(?:25[0-5]|2[0-4][0-9]|1[0-9][0-9]|[1-9]?[0-9])\.){3}(?:25[0-5]|2[0-4][0-9]|1[0-9][0-9]|[1-9]?[0-9]))|(?:(?:[0-9a-f]{1,4}:){0,2}[0-9a-f]{1,4})?::(?:[0-9a-f]{1,4}:){2}(?:[0-9a-f]{1,4}:[0-9a-f]{1,4}|(?:(?:25[0-5]|2[0-4][0-9]|1[0-9][0-9]|[1-9]?[0-9])\.){3}(?:25[0-5]|2[0-4][0-9]|1[0-9][0-9]|[1-9]?[0-9]))|(?:(?:[0-9a-f]{1,4}:){0,3}[0-9a-f]{1,4})?::[0-9a-f]{1,4}:(?:[0-9a-f]{1,4}:[0-9a-f]{1,4}|(?:(?:25[0-5]|2[0-4][0-9]|1[0-9][0-9]|[1-9]?[0-9])\.){3}(?:25[0-5]|2[0-4][0-9]|1[0-9][0-9]|[1-9]?[0-9]))|(?:(?:[0-9a-f]{1,4}:){0,4}[0-9a-f]{1,4})?::(?:[0-9a-f]{1,4}:[0-9a-f]{1,4}|(?:(?:25[0-5]|2[0-4][0-9]|1[0-9][0-9]|[1-9]?[0-9])\.){3}(?:25[0-5]|2[0-4][0-9]|1[0-9][0-9]|[1-9]?[0-9]))|(?:(?:[0-9a-f]{1,4}:){0,5}[0-9a-f]{1,4})?::[0-9a-f]{1,4}|(?:(?:[0-9a-f]{1,4}:){0,6}[0-9a-f]{1,4})?::)|v[0-9a-f]+\.[-a-z0-9._~!$&'()*+,;=:]+)\]|(?:(?:25[0-5]|2[0-4][0-9]|1[0-9][0-9]|[1-9]?[0-9])\.){3}(?:25[0-5]|2[0-4][0-9]|1[0-9][0-9]|[1-9]?[0-9])|(?:[-a-z0-9._~!$&'()*+,;=]|%[0-9a-f]{2})*)(?::[0-9]*)?(?:/(?:[-a-z0-9._~!$&'()*+,;=:@]|%[0-9a-f]{2})*)*|/(?:(?:[-a-z0-9._~!$&'()*+,;=:@]|%[0-9a-f]{2})+(?:/(?:[-a-z0-9._~!$&'()*+,;=:@]|%[0-9a-f]{2})*)*)?|(?:[-a-z0-9._~!$&'()*+,;=:@]|%[0-9a-f]{2})+(?:/(?:[-a-z0-9._~!$&'()*+,;=:@]|%[0-9a-f]{2})*)*)?|(?://(?:(?:[-a-z0-9._~!$&'()*+,;=:]|%[0-9a-f]{2})*@)?(?:\[(?:(?:(?:[0-9a-f]{1,4}:){6}(?:[0-9a-f]{1,4}:[0-9a-f]{1,4}|(?:(?:25[0-5]|2[0-4][0-9]|1[0-9][0-9]|[1-9]?[0-9])\.){3}(?:25[0-5]|2[0-4][0-9]|1[0-9][0-9]|[1-9]?[0-9]))|::(?:[0-9a-f]{1,4}:){5}(?:[0-9a-f]{1,4}:[0-9a-f]{1,4}|(?:(?:25[0-5]|2[0-4][0-9]|1[0-9][0-9]|[1-9]?[0-9])\.){3}(?:25[0-5]|2[0-4][0-9]|1[0-9][0-9]|[1-9]?[0-9]))|(?:[0-9a-f]{1,4})?::(?:[0-9a-f]{1,4}:){4}(?:[0-9a-f]{1,4}:[0-9a-f]{1,4}|(?:(?:25[0-5]|2[0-4][0-9]|1[0-9][0-9]|[1-9]?[0-9])\.){3}(?:25[0-5]|2[0-4][0-9]|1[0-9][0-9]|[1-9]?[0-9]))|(?:(?:[0-9a-f]{1,4}:){0,1}[0-9a-f]{1,4})?::(?:[0-9a-f]{1,4}:){3}(?:[0-9a-f]{1,4}:[0-9a-f]{1,4}|(?:(?:25[0-5]|2[0-4][0-9]|1[0-9][0-9]|[1-9]?[0-9])\.){3}(?:25[0-5]|2[0-4][0-9]|1[0-9][0-9]|[1-9]?[0-9]))|(?:(?:[0-9a-f]{1,4}:){0,2}[0-9a-f]{1,4})?::(?:[0-9a-f]{1,4}:){2}(?:[0-9a-f]{1,4}:[0-9a-f]{1,4}|(?:(?:25[0-5]|2[0-4][0-9]|1[0-9][0-9]|[1-9]?[0-9])\.){3}(?:25[0-5]|2[0-4][0-9]|1[0-9][0-9]|[1-9]?[0-9]))|(?:(?:[0-9a-f]{1,4}:){0,3}[0-9a-f]{1,4})?::[0-9a-f]{1,4}:(?:[0-9a-f]{1,4}:[0-9a-f]{1,4}|(?:(?:25[0-5]|2[0-4][0-9]|1[0-9][0-9]|[1-9]?[0-9])\.){3}(?:25[0-5]|2[0-4][0-9]|1[0-9][0-9]|[1-9]?[0-9]))|(?:(?:[0-9a-f]{1,4}:){0,4}[0-9a-f]{1,4})?::(?:[0-9a-f]{1,4}:[0-9a-f]{1,4}|(?:(?:25[0-5]|2[0-4][0-9]|1[0-9][0-9]|[1-9]?[0-9])\.){3}(?:25[0-5]|2[0-4][0-9]|1[0-9][0-9]|[1-9]?[0-9]))|(?:(?:[0-9a-f]{1,4}:){0,5}[0-9a-f]{1,4})?::[0-9a-f]{1,4}|(?:(?:[0-9a-f]{1,4}:){0,6}[0-9a-f]{1,4})?::)|v[0-9a-f]+\.[-a-z0-9._~!$&'()*+,;=:]+)\]|(?:(?:25[0-5]|2[0-4][0-9]|1[0-9][0-9]|[1-9]?[0-9])\.){3}(?:25[0-5]|2[0-4][0-9]|1[0-9][0-9]|[1-9]?[0-9])|(?:[-a-z0-9._~!$&'()*+,;=]|%[0-9a-f]{2})*)(?::[0-9]*)?(?:/(?:[-a-z0-9._~!$&'()*+,;=:@]|%[0-9a-f]{2})*)*|/(?:(?:[-a-z0-9._~!$&'()*+,;=:@]|%[0-9a-f]{2})+(?:/(?:[-a-z0-9._~!$&'()*+,;=:@]|%[0-9a-f]{2})*)*)?|(?:[-a-z0-9._~!$&'()*+,;=@]|%[0-9a-f]{2})+(?:/(?:[-a-z0-9._~!$&'()*+,;=:@]|%[0-9a-f]{2})*)*)?)(?:\?(?:[-a-z0-9._~!$&'()*+,;=:@/?]|%[0-9a-f]{2})*)?(?:#(?:[-a-z0-9._~!$&'()*+,;=:@/?]|%[0-9a-f]{2})*)?$\z""",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    public static bool IsDate(string value)
    {
        var match = DateRegex.Match(value);
        if (!match.Success) return false;
        var year = int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture);
        var month = int.Parse(match.Groups[2].Value, CultureInfo.InvariantCulture);
        var day = int.Parse(match.Groups[3].Value, CultureInfo.InvariantCulture);
        if (month < 1 || month > 12) return false;
        var max = month == 2 && IsLeapYear(year) ? 29 : Days[month];
        return day >= 1 && day <= max;
    }

    private static bool IsLeapYear(int year) => year % 4 == 0 && (year % 100 != 0 || year % 400 == 0);

    public static bool IsTime(string value, bool strictTimeZone = true)
    {
        var match = TimeRegex.Match(value);
        if (!match.Success) return false;
        var hasZ = match.Groups[5].Success;
        var hasOffset = match.Groups[6].Success;
        if (strictTimeZone && !hasZ && !hasOffset) return false;
        var hr = int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture);
        var min = int.Parse(match.Groups[2].Value, CultureInfo.InvariantCulture);
        var sec = int.Parse(match.Groups[3].Value, CultureInfo.InvariantCulture);
        if (hr > 23 || min > 59 || sec > 60) return false;
        var tzH = 0;
        var tzM = 0;
        if (hasOffset)
        {
            tzH = int.Parse(match.Groups[7].Value, CultureInfo.InvariantCulture);
            tzM = int.Parse(match.Groups[8].Value, CultureInfo.InvariantCulture);
            if (tzH > 23 || tzM > 59) return false;
        }
        if (sec < 60) return true;
        var tzSign = match.Groups[6].Value == "-" ? -1 : 1;
        var total = hr * 60 + min - tzSign * (tzH * 60 + tzM);
        return ((total % 1440) + 1440) % 1440 == 1439;
    }

    public static bool IsDateTime(string value)
    {
        var parts = Regex.Split(value, "T", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        return parts.Length == 2 && IsDate(parts[0]) && IsTime(parts[1]);
    }

    public static bool IsDuration(string value) => DurationRegex.IsMatch(value);
    public static bool IsEmail(string value) => EmailRegex.IsMatch(value);
    public static bool IsIdnEmail(string value) => IdnEmailRegex.IsMatch(value.Normalize(NormalizationForm.FormC));
    public static bool IsIPv4(string value) => Ipv4Regex.IsMatch(value);
    public static bool IsIPv6(string value) => Ipv6Regex.IsMatch(value);
    public static bool IsJsonPointer(string value) => JsonPointerRegex.IsMatch(value);
    public static bool IsJsonPointerUriFragment(string value) => JsonPointerUriFragmentRegex.IsMatch(value);
    public static bool IsRegex(string value) => SchemaRegex.IsValid(value);
    public static bool IsRelativeJsonPointer(string value) => RelativeJsonPointerRegex.IsMatch(value);
    public static bool IsUri(string value) => UriRegex.IsMatch(value);
    public static bool IsUriReference(string value) => UriReferenceRegex.IsMatch(value);
    public static bool IsUriTemplate(string value) => UriTemplateRegex.IsMatch(value);
    public static bool IsUuid(string value) => UuidRegex.IsMatch(value);
    public static bool IsUrl(string value) => CanParseUrl(value, null);

    public static bool IsIri(string value)
    {
        if (InvalidIriChars.IsMatch(value)) return false;
        if (InvalidPercentEncoding.IsMatch(value)) return false;
        var narrowed = value.Length < 2048 ? IpvFutureMatch.Replace(value, "[::1]", 1) : value;
        return CanParseUrl(narrowed, null);
    }

    public static bool IsIriReference(string value)
    {
        if (InvalidIriReferenceChars.IsMatch(value)) return false;
        if (MalformedScheme.IsMatch(value)) return false;
        return CanParseUrl(value, "http://example.com");
    }

    private static readonly Regex DottedQuad = new(@"(?<![0-9])([0-9]{1,3})\.([0-9]{1,3})\.([0-9]{1,3})\.([0-9]{1,3})(?![0-9])", RegexOptions.CultureInvariant);

    private static bool HasInvalidIpv4LeadingZero(string value)
    {
        foreach (Match match in DottedQuad.Matches(value))
        {
            for (var i = 1; i <= 4; i++)
            {
                var part = match.Groups[i].Value;
                if (part.Length > 1 && part[0] == '0') return true;
            }
        }
        return false;
    }

    private static bool CanParseUrl(string value, string? baseUri)
    {
        if (value.Length == 0) return false;
        if (baseUri is not null)
        {
            var resolved = SchemaUri.ResolveUri(value, baseUri);
            if (HasInvalidIpv4LeadingZero(resolved)) return false;
            return Uri.TryCreate(resolved, UriKind.Absolute, out _);
        }
        if (!Regex.IsMatch(value, @"^[A-Za-z][A-Za-z0-9+.\-]*:")) return false;
        if (HasInvalidIpv4LeadingZero(value)) return false;
        if (value.StartsWith("file:", StringComparison.OrdinalIgnoreCase))
            return value.Length > 5 && value[5] == '/';
        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri)) return false;
        return uri.Scheme.Length > 0;
    }

    public static bool IsHostname(string value)
    {
        if (value.Length == 0 || value.Length > 253) return false;
        if (value[^1] == '.') return false;
        return value.Split('.').All(IsHostnameLabel);
    }

    private static bool IsHostnameLabel(string value) =>
        value.Length is > 0 and <= 63 && (IsPunyLabel(value) || IsAsciiLabel(value));

    private static bool IsAsciiLabel(string value)
    {
        if (value.Length == 0) return false;
        if (value[0] == '-' || value[^1] == '-') return false;
        if (value.Length >= 4 && value[2] == '-' && value[3] == '-') return false;
        foreach (var c in value)
            if (!(char.IsAsciiLetterOrDigit(c) || c == '-')) return false;
        return true;
    }

    public static bool IsIdnHostname(string value)
    {
        if (value.Length == 0 || value.Contains(' ')) return false;
        var normalized = NormalizeHostname(value);
        if (normalized.Length > 253) return false;
        var labels = normalized.Split('.');
        var hasBidi = labels.Any(HasBidiChars);
        return labels.All(label => IsIdnLabel(label) && (!hasBidi || SatisfiesBidiRule(label)));
    }

    private static string NormalizeHostname(string value)
    {
        var mapped = new StringBuilder(value.Length);
        foreach (var rune in value.EnumerateRunes())
        {
            var cp = rune.Value;
            if (cp >= 0xff01 && cp <= 0xff5e) cp -= 0xfee0;
            mapped.Append(char.ConvertFromUtf32(cp));
        }
        var normalized = mapped.ToString().Normalize(NormalizationForm.FormC);
        var sb = new StringBuilder(normalized.Length);
        foreach (var rune in normalized.EnumerateRunes())
        {
            var cp = rune.Value;
            if (cp is 0x00ad or 0x034f or 0x200b || (cp >= 0x180b && cp <= 0x180d) ||
                (cp >= 0xfe00 && cp <= 0xfe0f) || (cp >= 0xe0100 && cp <= 0xe01ef))
                continue;
            if (cp is 0x002e or 0x3002 or 0xff0e or 0xff61) sb.Append('.');
            else sb.Append(char.ConvertFromUtf32(cp));
        }
        return sb.ToString();
    }

    private static bool IsIdnLabel(string value) =>
        value.Length is > 0 and <= 63 && (IsPunyLabel(value) || IsUnicodeLabel(value));

    private static bool HasNonAscii(string value)
    {
        foreach (var c in value) if (c > 0x7f) return true;
        return false;
    }

    private static bool IsPunyLabel(string value)
    {
        if (!value.StartsWith("xn--", StringComparison.OrdinalIgnoreCase)) return false;
        try
        {
            var body = value[4..].ToLowerInvariant();
            if (body.LastIndexOf('-') == 0) return false;
            var decoded = PunyDecode(body);
            if (!HasNonAscii(decoded)) return false;
            return IsUnicodeLabel(decoded);
        }
        catch
        {
            return false;
        }
    }

    private static bool IsUnicodeLabel(string value)
    {
        if (HasNonAscii(value) && PunyEncode(value).Length + 4 > 63) return false;
        if (HasRightToLeftCharacters(value) && !SatisfiesBidiRule(value)) return false;
        var cps = value.EnumerateRunes().Select(r => r.Value).ToArray();
        if (cps.Length == 0) return false;
        if (cps[0] == '-' || cps[^1] == '-') return false;
        if (cps.Length >= 4 && cps[2] == '-' && cps[3] == '-') return false;
        if (IsCombiningMark(cps[0])) return false;
        var hasJapanese = false;
        for (var i = 0; i < cps.Length; i++)
        {
            var cp = cps[i];
            if (IsRfc5892Disallowed(cp)) return false;
            if (!IsPermittedCategory(cp)) return false;
            if (IsJapaneseScript(cp)) hasJapanese = true;
            var prev = i > 0 ? cps[i - 1] : -1;
            var next = i + 1 < cps.Length ? cps[i + 1] : -1;
            switch (cp)
            {
                case 0x00b7:
                    if (prev != 0x006c || next != 0x006c) return false;
                    break;
                case 0x0375:
                    if (next < 0 || !IsGreekScript(next)) return false;
                    break;
                case 0x05f3:
                case 0x05f4:
                    if (prev < 0 || !IsHebrewScript(prev)) return false;
                    break;
                case 0x200c:
                    if (prev < 0 || (prev < 0x0080 && !IsVirama(prev))) return false;
                    break;
                case 0x200d:
                    if (prev < 0 || !IsVirama(prev)) return false;
                    break;
                case 0x30fb:
                    break;
            }
        }
        if (value.Contains('\u30fb') && !hasJapanese) return false;
        return true;
    }

    private static bool IsRfc5892Disallowed(int cp) =>
        cp is 0x0640 or 0x07fa or 0x302e or 0x302f or 0x303b ||
        (cp >= 0x3031 && cp <= 0x3035);

    private static bool IsPermittedCategory(int cp)
    {
        if (cp is '-' or '+' or '.' or ',' or ':' or '/') return true;
        if (cp is 0x00b7 or 0x0375 or 0x05f3 or 0x05f4 or 0x200c or 0x200d or 0x30fb) return true;
        if (cp is 0x00df or 0x03c2 or 0x06fd or 0x06fe or 0x0f0b or 0x3007) return true;
        var category = UnicodeCategoryOf(cp);
        return category is UnicodeCategory.UppercaseLetter or UnicodeCategory.LowercaseLetter or
            UnicodeCategory.TitlecaseLetter or UnicodeCategory.ModifierLetter or UnicodeCategory.OtherLetter or
            UnicodeCategory.DecimalDigitNumber or UnicodeCategory.NonSpacingMark or UnicodeCategory.SpacingCombiningMark;
    }

    private static UnicodeCategory UnicodeCategoryOf(int cp)
    {
        if (cp <= 0xFFFF) return char.GetUnicodeCategory((char)cp);
        return CharUnicodeInfo.GetUnicodeCategory(cp);
    }

    private static bool IsCombiningMark(int cp) => UnicodeCategoryOf(cp) is
        UnicodeCategory.NonSpacingMark or UnicodeCategory.SpacingCombiningMark or UnicodeCategory.EnclosingMark;

    private static bool IsVirama(int cp) => cp is
        0x094d or 0x09cd or 0x0a4d or 0x0acd or 0x0b4d or 0x0bcd or 0x0c4d or 0x0ccd or 0x0d3b or 0x0d3c or
        0x0d4d or 0x0dca or 0x1b44 or 0x1baa or 0x1bab or 0xa9c0 or 0x11046 or 0x1107f or 0x110b9 or 0x11133 or
        0x11134 or 0x111c0 or 0x11235 or 0x1134d or 0x11442 or 0x114c2 or 0x115bf or 0x1163f or 0x116b6 or
        0x11c3f or 0x11d44 or 0x11d45;

    private static bool IsGreekScript(int cp) =>
        (cp >= 0x0370 && cp <= 0x03ff) || (cp >= 0x1f00 && cp <= 0x1fff);

    private static bool IsHebrewScript(int cp) => cp >= 0x0590 && cp <= 0x05ff;

    private static bool IsJapaneseScript(int cp) =>
        (cp >= 0x3041 && cp <= 0x3096) || (cp >= 0x309d && cp <= 0x309f) ||
        (cp >= 0x30a1 && cp <= 0x30fa) || (cp >= 0x30fc && cp <= 0x30ff) ||
        (cp >= 0x31f0 && cp <= 0x31ff) || (cp >= 0x3400 && cp <= 0x4dbf) ||
        (cp >= 0x4e00 && cp <= 0x9fff) || (cp >= 0xf900 && cp <= 0xfaff) ||
        (cp >= 0x20000 && cp <= 0x2fa1f);

    private static bool IsArabicLetterScript(int cp) =>
        (cp >= 0x0600 && cp <= 0x06ff) || (cp >= 0x0750 && cp <= 0x077f) ||
        (cp >= 0x08a0 && cp <= 0x08ff) || (cp >= 0xfb50 && cp <= 0xfdff) ||
        (cp >= 0xfe70 && cp <= 0xfeff) || (cp >= 0x0700 && cp <= 0x074f) ||
        (cp >= 0x0780 && cp <= 0x07bf) || (cp >= 0x0840 && cp <= 0x085f);

    private static bool IsEuropeanNumber(int cp) => (cp >= 0x0030 && cp <= 0x0039) || (cp >= 0x06f0 && cp <= 0x06f9);
    private static bool IsArabicIndicDigit(int cp) => cp >= 0x0660 && cp <= 0x0669;
    private static bool HasBidiChars(string value)
    {
        if (value.StartsWith("xn--", StringComparison.OrdinalIgnoreCase))
        {
            try { return HasRightToLeftCharacters(PunyDecode(value[4..].ToLowerInvariant())); }
            catch { return false; }
        }
        return HasRightToLeftCharacters(value);
    }

    private static bool HasRightToLeftCharacters(string value)
    {
        foreach (var rune in value.EnumerateRunes())
        {
            var cls = GetBidiClass(rune.Value);
            if (cls is "R" or "AL" or "AN") return true;
        }
        return false;
    }

    private static string GetBidiClass(int cp)
    {
        if (IsEuropeanNumber(cp)) return "EN";
        if (IsArabicIndicDigit(cp)) return "AN";
        var category = UnicodeCategoryOf(cp);
        if (category == UnicodeCategory.NonSpacingMark) return "NSM";
        if (IsHebrewScript(cp)) return "R";
        if (IsArabicLetterScript(cp)) return "AL";
        if (category is UnicodeCategory.UppercaseLetter or UnicodeCategory.LowercaseLetter or
            UnicodeCategory.TitlecaseLetter or UnicodeCategory.ModifierLetter or UnicodeCategory.OtherLetter)
            return "L";
        return "ON";
    }

    private static bool SatisfiesBidiRule(string value)
    {
        var isRtl = false;
        var allowed = new HashSet<string> { "L", "EN", "ES", "CS", "ET", "ON", "BN", "NSM" };
        var sawEn = false;
        var sawAn = false;
        var first = true;
        foreach (var rune in value.EnumerateRunes())
        {
            var bidiClass = GetBidiClass(rune.Value);
            if (first)
            {
                if (bidiClass is not ("L" or "R" or "AL")) return false;
                isRtl = bidiClass is "R" or "AL";
                allowed = isRtl
                    ? new HashSet<string> { "R", "AL", "AN", "EN", "ES", "CS", "ET", "ON", "BN", "NSM" }
                    : new HashSet<string> { "L", "EN", "ES", "CS", "ET", "ON", "BN", "NSM" };
                first = false;
            }
            if (!allowed.Contains(bidiClass)) return false;
            if (bidiClass == "EN") sawEn = true;
            else if (bidiClass == "AN") sawAn = true;
        }
        if (isRtl && sawEn && sawAn) return false;
        return true;
    }

    private const int PunyBase = 36;
    private const int PunyTmin = 1;
    private const int PunyTmax = 26;
    private const int PunySkew = 38;
    private const int PunyDamp = 700;
    private const int PunyInitialBias = 72;
    private const int PunyInitialN = 128;

    private static long PunyAdapt(long delta, int numPoints, bool firstTime)
    {
        delta = firstTime ? delta / PunyDamp : delta >> 1;
        delta += delta / numPoints;
        var k = 0;
        while (delta > ((PunyBase - PunyTmin) * PunyTmax) >> 1)
        {
            delta /= PunyBase - PunyTmin;
            k += PunyBase;
        }
        return k + ((PunyBase - PunyTmin + 1) * delta) / (delta + PunySkew);
    }

    private static string PunyDecode(string value)
    {
        var output = new List<int>();
        var n = PunyInitialN;
        long i = 0;
        long bias = PunyInitialBias;
        var delim = value.LastIndexOf('-');
        if (delim > 0)
        {
            for (var j = 0; j < delim; j++)
            {
                var cp = value[j];
                if (cp >= 128) throw new FormatException("invalid punycode");
                output.Add(cp);
            }
        }
        var inIdx = delim < 0 ? 0 : delim + 1;
        while (inIdx < value.Length)
        {
            var oldi = i;
            long w = 1;
            long k = PunyBase;
            while (true)
            {
                if (inIdx >= value.Length) throw new FormatException("invalid punycode");
                var ch = value[inIdx++];
                int digit;
                if (ch >= 0x61 && ch <= 0x7a) digit = ch - 0x61;
                else if (ch >= 0x30 && ch <= 0x39) digit = ch - 0x30 + 26;
                else throw new FormatException("invalid punycode");
                i += digit * w;
                var t = k <= bias ? PunyTmin : k >= bias + PunyTmax ? PunyTmax : (int)(k - bias);
                if (digit < t) break;
                w *= PunyBase - t;
                k += PunyBase;
                if (i > int.MaxValue || w > int.MaxValue) throw new FormatException("invalid punycode");
            }
            var outLen = output.Count + 1;
            bias = PunyAdapt(i - oldi, outLen, oldi == 0);
            n += (int)(i / outLen);
            i %= outLen;
            output.Insert((int)i, n);
            i++;
        }
        var sb = new StringBuilder();
        foreach (var cp in output)
        {
            if (cp < 0 || cp > 0x10FFFF || (cp >= 0xD800 && cp <= 0xDFFF)) throw new FormatException("invalid punycode");
            sb.Append(char.ConvertFromUtf32(cp));
        }
        return sb.ToString();
    }

    private static string PunyEncode(string input)
    {
        var basic = new StringBuilder();
        var codePoints = new List<int>();
        foreach (var rune in input.EnumerateRunes())
        {
            if (rune.Value < 0x80) basic.Append((char)rune.Value);
            codePoints.Add(rune.Value);
        }
        var result = new StringBuilder();
        if (basic.Length > 0) result.Append(basic).Append('-');
        var n = PunyInitialN;
        long delta = 0;
        long bias = PunyInitialBias;
        var handled = basic.Length;
        while (handled < codePoints.Count)
        {
            var m = int.MaxValue;
            foreach (var cp in codePoints) if (cp >= n && cp < m) m = cp;
            delta += (long)(m - n) * (handled + 1);
            n = m;
            foreach (var cp in codePoints)
            {
                if (cp < n) delta++;
                if (cp != n) continue;
                var q = delta;
                for (long k = PunyBase; ; k += PunyBase)
                {
                    var t = k <= bias ? PunyTmin : k >= bias + PunyTmax ? PunyTmax : (int)(k - bias);
                    if (q < t) break;
                    var digit = t + (q - t) % (PunyBase - t);
                    result.Append(DigitToChar((int)digit));
                    q = (q - t) / (PunyBase - t);
                }
                result.Append(DigitToChar((int)q));
                bias = PunyAdapt(delta, handled + 1, handled == basic.Length);
                delta = 0;
                handled++;
            }
            delta++;
            n++;
        }
        return result.ToString();
    }

    private static char DigitToChar(int digit) =>
        digit < 26 ? (char)(digit + 0x61) : (char)(digit - 26 + 0x30);
}
