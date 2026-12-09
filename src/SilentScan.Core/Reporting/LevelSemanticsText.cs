using System.Globalization;
using SilentScan.Core.Predicates;

namespace SilentScan.Core.Reporting;

internal static class LevelSemanticsText
{
    private const string Boundary = "130";

    public static string Message(LevelSemanticsFinding finding)
    {
        var level = finding.DatabaseLevel?.ToString(CultureInfo.InvariantCulture) ?? "the current";
        var change = finding.Kind switch
        {
            LevelSemanticsKind.ConvertNullStyle => finding.Advisory
                ? $"returns the converted value at database compatibility level {level} but NULL from level {Boundary}"
                : "returns NULL at this compatibility level instead of the converted value",
            LevelSemanticsKind.DatetimeSubsecondPart => $"returns a rounded value at database compatibility level {level} but a truncated one from level {Boundary}, so a datetime ending in .003 or .007 gives a different number",
            LevelSemanticsKind.DatetimeIntegerNoon => $"rounds up one tick early at database compatibility level {level} (at 11:59:59.997, and at noon on dates before 1900-01-01) but not from level {Boundary}",
            LevelSemanticsKind.DatetimeExactNumeric => $"goes through a floating-point value at database compatibility level {level} but is exact from level {Boundary}, so halves and fractions at four or more decimal places can round differently",
            LevelSemanticsKind.TimeToDatetimeCarry => $"clamps a time that rounds up to 24:00 to the last moment of 1900-01-01 at database compatibility level {level} but carries it into 1900-01-02 from level {Boundary}",
            LevelSemanticsKind.FloatToDecimalDigits => $"keeps at most 17 significant digits at database compatibility level {level} but gives the exact value of the float from level {Boundary}",
            LevelSemanticsKind.SmallmoneyProductSign => $"returns -0.0001 for a positive product between 0.00005 and 0.0001 at database compatibility level {level} but +0.0001 from level {Boundary}",
            LevelSemanticsKind.BigintRoundLength => $"raises an arithmetic overflow error at database compatibility level {level} but returns 0 from level {Boundary}",
            LevelSemanticsKind.StringBitSignOrSpace => $"raises a conversion error at database compatibility level {level} but returns a value from level {Boundary}",
            _ => throw new ArgumentOutOfRangeException(nameof(finding), finding.Kind, "Unhandled LevelSemanticsKind."),
        };

        var lead = $"{finding.Expression} ({finding.Detail}) ";
        return finding.Advisory && finding.Kind != LevelSemanticsKind.ConvertNullStyle
            ? $"{lead}{change} - the result changes when the database moves to level {Boundary}."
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
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "Unhandled LevelSemanticsKind."),
    };
}
