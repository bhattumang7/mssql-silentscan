using SilentScan.Core.Predicates;
using SilentScan.Core.Reporting.Sarif;

namespace SilentScan.Core.Reporting.RuleDocs.ControlFlow;

internal static class FormatReturnsNull
{
    public static string RuleId => SarifRuleCatalog.ControlFlowRiskRuleId(ControlFlowRiskFindingKind.FormatReturnsNull);

    public static RuleDocContent Content { get; } = new(
        WhyItMatters: """
            `FORMAT` returns NULL, with no error, when the format string is not valid for the type of the value. A
            TIME value follows .NET TimeSpan rules, where ':', '.', spaces and 'HH' must not appear unescaped;
            the 'D' and 'X' specifiers work only on integers and 'R' not on integers.
            """,
        HowToFixIt: """
            Use a format string valid for the value type, escaping literal separators in a TIME format.
            """,
        Examples:
        [
            new RuleDocExample(
                Title: "A clock format applied to a TIME value",
                NoncompliantSql: """
                    CREATE TABLE dbo.Shifts (Starts TIME(0) NOT NULL);
                    SELECT FORMAT(Starts, 'HH:mm') FROM dbo.Shifts;
                    """,
                NoncompliantExplanation: "Every row returns NULL.",
                CompliantSql: """
                    SELECT FORMAT(Starts, 'hh\\:mm') FROM dbo.Shifts;
                    """,
                CompliantExplanation: "The separator is escaped and the hour specifier is lower case."),
        ]);
}
