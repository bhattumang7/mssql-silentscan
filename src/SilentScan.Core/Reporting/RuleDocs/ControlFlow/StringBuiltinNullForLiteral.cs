using SilentScan.Core.Predicates;
using SilentScan.Core.Reporting.Sarif;

namespace SilentScan.Core.Reporting.RuleDocs.ControlFlow;

internal static class StringBuiltinNullForLiteral
{
    public static string RuleId => SarifRuleCatalog.ControlFlowRiskRuleId(ControlFlowRiskFindingKind.StringBuiltinNullForLiteral);

    public static RuleDocContent Content { get; } = new(
        WhyItMatters: """
            `SPACE` and `REPLICATE` with a negative count, and `STUFF` with a start below 1 or a negative length, return
            NULL with no error. The NULL then spreads through concatenation and is stored or compared as unknown.
            A start of 0 is the usual sign of a zero-based index.
            """,
        HowToFixIt: """
            Pass a count of 0 or more, and a STUFF start of 1 or more.
            """,
        Examples:
        [
            new RuleDocExample(
                Title: "A zero-based STUFF start",
                NoncompliantSql: """
                    CREATE TABLE dbo.Codes (Code VARCHAR(20) NOT NULL);
                    SELECT STUFF(Code, 0, 1, 'X') FROM dbo.Codes;
                    """,
                NoncompliantExplanation: "Positions start at 1, so every row returns NULL.",
                CompliantSql: """
                    SELECT STUFF(Code, 1, 1, 'X') FROM dbo.Codes;
                    """,
                CompliantExplanation: "The first character is replaced."),
        ]);
}
