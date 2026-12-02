using System.Text.RegularExpressions;

namespace SilentScan.Core.Predicates;

internal static partial class DynamicSetOnlyString
{
    public static bool IsSetOnly(string text) => SetOnly().IsMatch(text);

    [GeneratedRegex(
        @"^\s*(SET\s+(DATEFIRST\s+[1-7]|DATEFORMAT\s+(mdy|dmy|ymd|ydm|myd|dym)|LANGUAGE\s+\w+|NOCOUNT\s+(ON|OFF)|TRANSACTION\s+ISOLATION\s+LEVEL\s+(READ\s+UNCOMMITTED|READ\s+COMMITTED|REPEATABLE\s+READ|SNAPSHOT|SERIALIZABLE))\s*;?\s*)+$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
        matchTimeoutMilliseconds: 1000)]
    private static partial Regex SetOnly();
}
