using SilentScan.Core.Predicates;
using SilentScan.Core.Reporting.Sarif;

namespace SilentScan.Core.Reporting.RuleDocs.ControlFlow;

internal static class BulkInsertSkipsConstraints
{
    public static string RuleId => SarifRuleCatalog.ControlFlowRiskRuleId(ControlFlowRiskFindingKind.BulkInsertSkipsConstraints);

    public static RuleDocContent Content { get; } = new(
        WhyItMatters: """
            BULK INSERT does not check the table's CHECK and FOREIGN KEY constraints unless CHECK_CONSTRAINTS is
            given. Rows that break them are stored without an error, and the constraints are marked not trusted, so
            the optimizer no longer uses them either.
            """,
        HowToFixIt: """
            Add CHECK_CONSTRAINTS, or revalidate after the load with ALTER TABLE ... WITH CHECK CHECK CONSTRAINT ALL.
            """,
        Examples:
        [
            new RuleDocExample(
                Title: "Loading a table that has constraints",
                NoncompliantSql: """
                    CREATE TABLE dbo.Orders (OrderId INT NOT NULL CHECK (OrderId > 0));
                    GO
                    BULK INSERT dbo.Orders FROM 'orders.csv';
                    """,
                NoncompliantExplanation: "Rows that break the constraints on dbo.Orders are loaded.",
                CompliantSql: """
                    CREATE TABLE dbo.Orders (OrderId INT NOT NULL CHECK (OrderId > 0));
                    GO
                    BULK INSERT dbo.Orders FROM 'orders.csv' WITH (CHECK_CONSTRAINTS);
                    """,
                CompliantExplanation: "The constraints are checked for every loaded row."),
        ]);
}
