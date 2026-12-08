using SilentScan.Core.Predicates;
using SilentScan.Core.Reporting.Sarif;

namespace SilentScan.Core.Reporting.RuleDocs.ControlFlow;

internal static class MoneyMultiplicationRounded
{
    public static string RuleId => SarifRuleCatalog.ControlFlowRiskRuleId(ControlFlowRiskFindingKind.MoneyMultiplicationRounded);

    public static RuleDocContent Content { get; } = new(
        WhyItMatters: """
            The product of two `MONEY` or `SMALLMONEY` values is itself money, so it is rounded to four decimal places
            before anything else uses it: 19.99 * 1.0875 gives 21.7391, not 21.739125. Further arithmetic and
            totals carry the rounding error.
            """,
        HowToFixIt: """
            Convert one operand to a DECIMAL type before multiplying.
            """,
        Examples:
        [
            new RuleDocExample(
                Title: "A price multiplied by a money rate",
                NoncompliantSql: """
                    CREATE TABLE dbo.Lines (Price MONEY NOT NULL, Rate MONEY NOT NULL);
                    SELECT SUM(Price * Rate) FROM dbo.Lines;
                    """,
                NoncompliantExplanation: "Each product is cut to four decimals before the sum.",
                CompliantSql: """
                    SELECT SUM(CAST(Price AS DECIMAL(19,4)) * Rate) FROM dbo.Lines;
                    """,
                CompliantExplanation: "The product keeps its full scale."),
        ]);
}
