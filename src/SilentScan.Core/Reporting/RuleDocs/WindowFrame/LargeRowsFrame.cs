using SilentScan.Core.Predicates;
using SilentScan.Core.Reporting.Sarif;

namespace SilentScan.Core.Reporting.RuleDocs.WindowFrame;

internal static class LargeRowsFrame
{
    public static string RuleId => SarifRuleCatalog.WindowFrameRuleId(WindowFrameFindingKind.LargeRowsFrame);

    public static RuleDocContent Content { get; } = new(
        WhyItMatters: """
            The Window Spool stays in memory only for short frames. A `ROWS` frame reaching 9999 or more rows back, or 10000 or more ahead, uses a tempdb worktable.
            """,
        HowToFixIt: """
            Narrow the frame, or use `UNBOUNDED PRECEDING` for a running total.
            """,
        Examples:
        [
            new RuleDocExample(
                Title: "Very wide moving sum",
                NoncompliantSql: """
                    SELECT SUM(Amount) OVER (ORDER BY Id ROWS 20000 PRECEDING) FROM dbo.Sales;
                    """,
                NoncompliantExplanation: "The spool uses tempdb.",
                CompliantSql: """
                    SELECT SUM(Amount) OVER (ORDER BY Id ROWS 1000 PRECEDING) FROM dbo.Sales;
                    """,
                CompliantExplanation: "The spool stays in memory."),
        ]);
}
