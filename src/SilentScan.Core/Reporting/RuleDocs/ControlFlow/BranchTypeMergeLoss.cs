using SilentScan.Core.Predicates;
using SilentScan.Core.Reporting.Sarif;

namespace SilentScan.Core.Reporting.RuleDocs.ControlFlow;

internal static class BranchTypeMergeLoss
{
    public static string RuleId => SarifRuleCatalog.ControlFlowRiskRuleId(ControlFlowRiskFindingKind.BranchTypeMergeLoss);

    public static RuleDocContent Content { get; } = new(
        WhyItMatters: """
            `CASE`, `COALESCE` and `IIF` return one type, chosen by data type precedence from all of
            their branches, and every branch is converted to it. A `DECIMAL(10, 4)` column merged
            with a `DECIMAL(38, 0)` column gives a `DECIMAL(38, 0)`, so 1.2345 comes back as 1. An
            integer or wide decimal merged with `FLOAT` loses digits beyond binary precision, and a
            `VARCHAR(8000)` merged with an `NVARCHAR(50)` is cut to `NVARCHAR(4000)`. Nothing is
            raised.

            `GREATEST` and `LEAST` merge their arguments into one type in the same way.
            """,
        HowToFixIt: """
            Cast every branch to a type that holds all of them (`CAST(Price AS DECIMAL(38, 4))`),
            or make the branch types identical.
            """,
        Examples:
        [
            new RuleDocExample(
                Title: "Decimals of different scale in one CASE",
                NoncompliantSql: """
                    CREATE TABLE dbo.Lines (Kind INT NOT NULL, Price DECIMAL(10, 4) NOT NULL, BigAmount DECIMAL(38, 0) NOT NULL);
                    SELECT CASE WHEN Kind = 1 THEN Price ELSE BigAmount END FROM dbo.Lines;
                    """,
                NoncompliantExplanation: "Price is DECIMAL(10, 4) and BigAmount is DECIMAL(38, 0), so the result has no decimals.",
                CompliantSql: """
                    SELECT CASE WHEN Kind = 1 THEN Price ELSE CAST(BigAmount AS DECIMAL(34, 4)) END FROM dbo.Lines;
                    """,
                CompliantExplanation: "Both branches fit DECIMAL(38, 4)."),
        ]);
}
