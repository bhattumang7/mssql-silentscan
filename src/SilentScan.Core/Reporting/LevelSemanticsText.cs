using System.Globalization;
using SilentScan.Core.Predicates;

namespace SilentScan.Core.Reporting;

internal static class LevelSemanticsText
{
    public static string Message(LevelSemanticsFinding finding)
    {
        var level = finding.DatabaseLevel?.ToString(CultureInfo.InvariantCulture) ?? "the current";
        var boundary = LevelSemantics.BoundaryLevelOf(finding.Kind).ToString(CultureInfo.InvariantCulture);
        var change = finding.Kind switch
        {
            LevelSemanticsKind.ConvertNullStyle => finding.Advisory
                ? $"returns the converted value at database compatibility level {level} but NULL from level {boundary}"
                : "returns NULL at this compatibility level instead of the converted value",
            LevelSemanticsKind.DatetimeSubsecondPart => $"returns a rounded value at database compatibility level {level} but a truncated one from level {boundary}, so a datetime ending in .003 or .007 gives a different number",
            LevelSemanticsKind.DatetimeIntegerNoon => $"rounds up one tick early at database compatibility level {level} (at 11:59:59.997, and at noon on dates before 1900-01-01) but not from level {boundary}",
            LevelSemanticsKind.DatetimeExactNumeric => $"goes through a floating-point value at database compatibility level {level} but is exact from level {boundary}, so halves and fractions at four or more decimal places can round differently",
            LevelSemanticsKind.TimeToDatetimeCarry => $"clamps a time that rounds up to 24:00 to the last moment of 1900-01-01 at database compatibility level {level} but carries it into 1900-01-02 from level {boundary}",
            LevelSemanticsKind.FloatToDecimalDigits => $"keeps at most 17 significant digits at database compatibility level {level} but gives the exact value of the float from level {boundary}",
            LevelSemanticsKind.SmallmoneyProductSign => $"returns -0.0001 for a positive product between 0.00005 and 0.0001 at database compatibility level {level} but +0.0001 from level {boundary}",
            LevelSemanticsKind.BigintRoundLength => $"raises an arithmetic overflow error at database compatibility level {level} but returns 0 from level {boundary}",
            LevelSemanticsKind.StringBitSignOrSpace => $"raises a conversion error at database compatibility level {level} but returns a value from level {boundary}",
            LevelSemanticsKind.XmlExistNullPolarity => $"includes rows where the xml column is NULL at database compatibility level {level} but excludes them from level {boundary}",
            LevelSemanticsKind.DbcsSubstringEmptyVsNull => $"returns NULL when SUBSTRING walks past the end of a DBCS varchar value at database compatibility level {level} but returns an empty string from level {boundary}",
            LevelSemanticsKind.OpenXmlAliasDecimalScale => $"drops the scale and caps precision at 18 for an alias decimal column at database compatibility level {level} but preserves the alias precision and scale from level {boundary}",
            LevelSemanticsKind.SoundexAlgorithmChange => $"returns the legacy SOUNDEX code at database compatibility level {level} but a different code from level {boundary}",
            LevelSemanticsKind.DateToStringLanguage => $"uses English month abbreviations regardless of session language at database compatibility level {level} but uses the session language from level {boundary}",
            LevelSemanticsKind.MergeActionCollation => $"uses the catalog collation for MERGE $action at database compatibility level {level} but uses the database collation from level {boundary}",
            LevelSemanticsKind.NumericToDatetimeFraction => $"truncates the fraction of a day below one 1/300 second tick at database compatibility level {level} but rounds it to the nearest tick from level {boundary}, so a value such as 0.1 day that is a whole number of ticks in decimal can land one tick (about 3.3 ms) lower",
            _ => throw new ArgumentOutOfRangeException(nameof(finding), finding.Kind, "Unhandled LevelSemanticsKind."),
        };

        var lead = $"{finding.Expression} ({finding.Detail}) ";
        return finding.Advisory && finding.Kind != LevelSemanticsKind.ConvertNullStyle
            ? $"{lead}{change} - the result changes when the database moves to level {boundary}."
            : $"{lead}{change}.";
    }

    public static string Heading(LevelSemanticsKind kind) => kind switch
    {
        LevelSemanticsKind.ConvertNullStyle => "CONVERT with a NULL style",
        LevelSemanticsKind.DatetimeSubsecondPart => "Sub-second parts of a datetime",
        LevelSemanticsKind.DatetimeIntegerNoon => "datetime converted to an integer near noon",
        LevelSemanticsKind.DatetimeExactNumeric => "datetime converted to decimal or money",
        LevelSemanticsKind.TimeToDatetimeCarry => "time converted to a datetime type near 24:00",
        LevelSemanticsKind.FloatToDecimalDigits => "float or real converted to a wide decimal",
        LevelSemanticsKind.SmallmoneyProductSign => "smallmoney multiplication with a tiny product",
        LevelSemanticsKind.BigintRoundLength => "ROUND of a bigint to a very negative length",
        LevelSemanticsKind.StringBitSignOrSpace => "String with a sign or leading spaces converted to bit",
        LevelSemanticsKind.XmlExistNullPolarity => "xml .exist() negative comparison on a nullable column",
        LevelSemanticsKind.DbcsSubstringEmptyVsNull => "SUBSTRING on a DBCS varchar past the end",
        LevelSemanticsKind.OpenXmlAliasDecimalScale => "OPENXML WITH column using an alias decimal type",
        LevelSemanticsKind.SoundexAlgorithmChange => "SOUNDEX of a constant whose code changes at level 110",
        LevelSemanticsKind.DateToStringLanguage => "date converted to text with a month-name style",
        LevelSemanticsKind.MergeActionCollation => "MERGE OUTPUT $action under a separate catalog collation",
        LevelSemanticsKind.NumericToDatetimeFraction => "float, decimal or money converted to datetime",
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "Unhandled LevelSemanticsKind."),
    };
}
