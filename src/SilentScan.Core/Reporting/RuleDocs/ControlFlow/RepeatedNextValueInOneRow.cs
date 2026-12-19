using SilentScan.Core.Predicates;
using SilentScan.Core.Reporting.Sarif;

namespace SilentScan.Core.Reporting.RuleDocs.ControlFlow;

internal static class RepeatedNextValueInOneRow
{
    public static string RuleId => SarifRuleCatalog.ControlFlowRiskRuleId(ControlFlowRiskFindingKind.RepeatedNextValueInOneRow);

    public static RuleDocContent Content { get; } = new(
        WhyItMatters: """
            The sequence advances once for the row, so both columns get the same number.
            """,
        HowToFixIt: """
            Use separate statements, or derive one value from the other.
            """,
        Examples:
        [
            new RuleDocExample(
                Title: "Two identifiers from one sequence",
                NoncompliantSql: """
                    INSERT INTO dbo.Pair (First, Second) VALUES (NEXT VALUE FOR dbo.Ids, NEXT VALUE FOR dbo.Ids);
                    """,
                NoncompliantExplanation: "Both columns are equal.",
                CompliantSql: """
                    INSERT INTO dbo.Pair (First, Second) VALUES (NEXT VALUE FOR dbo.Ids, NEXT VALUE FOR dbo.OtherIds);
                    """,
                CompliantExplanation: "Each column has its own number."),
        ]);
}
