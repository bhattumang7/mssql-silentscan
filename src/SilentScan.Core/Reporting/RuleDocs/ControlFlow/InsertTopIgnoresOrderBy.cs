using SilentScan.Core.Predicates;
using SilentScan.Core.Reporting.Sarif;

namespace SilentScan.Core.Reporting.RuleDocs.ControlFlow;

internal static class InsertTopIgnoresOrderBy
{
    public static string RuleId => SarifRuleCatalog.ControlFlowRiskRuleId(ControlFlowRiskFindingKind.InsertTopIgnoresOrderBy);

    public static RuleDocContent Content { get; } = new(
        WhyItMatters: """
            In `INSERT TOP (n) INTO t SELECT ... ORDER BY x` the `TOP` belongs to the `INSERT`, not to
            the `SELECT`. The `ORDER BY` cannot choose which rows are inserted: SQL Server inserts any
            `n` rows of the source. The statement runs without error and the wrong rows are loaded.
            """,
        HowToFixIt: """
            Put the `TOP` in the `SELECT`: `INSERT INTO t SELECT TOP (n) ... ORDER BY x`.
            """,
        Examples:
        [
            new RuleDocExample(
                Title: "TOP on the INSERT with an ORDER BY",
                NoncompliantSql: """
                    INSERT TOP (3) INTO dbo.Leaders (Score)
                    SELECT Score FROM dbo.Scores ORDER BY Score DESC;
                    """,
                NoncompliantExplanation: "Any three scores are inserted, not the three highest.",
                CompliantSql: """
                    INSERT INTO dbo.Leaders (Score)
                    SELECT TOP (3) Score FROM dbo.Scores ORDER BY Score DESC;
                    """,
                CompliantExplanation: "The ORDER BY now decides which three rows the TOP keeps."),
        ]);
}
