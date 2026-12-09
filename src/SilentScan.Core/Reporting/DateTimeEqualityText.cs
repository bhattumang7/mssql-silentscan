using System.Globalization;
using SilentScan.Core.Predicates;

namespace SilentScan.Core.Reporting;

internal static class DateTimeEqualityText
{
    public static string Message(DateTimeEqualityFinding finding)
    {
        var level = finding.DatabaseLevel?.ToString(CultureInfo.InvariantCulture) ?? "the current";
        return finding.Advisory
            ? $"DATETIME '{finding.DateTimeOperand}' is compared ({finding.Comparison}) with '{finding.FinerOperand}' ({finding.FinerTypeDisplay}) - at database compatibility level {level} the DATETIME value is rounded to milliseconds first, from level 130 it is compared exactly, so a value showing .003 or .007 matches and orders differently and the result changes when the database moves to level 130."
            : $"DATETIME '{finding.DateTimeOperand}' is compared for equality ({finding.Comparison}) with '{finding.FinerOperand}' ({finding.FinerTypeDisplay}) - the DATETIME value is converted exactly, so a value showing the same milliseconds does not compare equal.";
    }
}
