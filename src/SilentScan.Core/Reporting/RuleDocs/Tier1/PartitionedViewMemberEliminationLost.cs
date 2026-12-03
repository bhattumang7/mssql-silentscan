using SilentScan.Core.Predicates;
using SilentScan.Core.Reporting.Sarif;

namespace SilentScan.Core.Reporting.RuleDocs.Tier1;

internal static class PartitionedViewMemberEliminationLost
{
    public static string RuleId => SarifRuleCatalog.Tier1RuleId(SargabilityFindingKind.PartitionedViewMemberEliminationLost);

    public static RuleDocContent Content { get; } = new(
        WhyItMatters: """
            A view that is a UNION ALL of member tables, each holding one slice of the data and
            each carrying a trusted CHECK constraint on the column that defines the slice, lets
            SQL Server leave members out of a query. The engine pushes the predicate into every
            member and compares it with the member's CHECK constraint: a bare column compared
            with a value that the constraint rules out removes the member from the plan, and a
            bare column compared with a variable keeps the member behind a startup filter that
            skips it at run time.

            When the view column is wrapped in a function, arithmetic or a CAST or CONVERT, the
            engine cannot compare the predicate with the constraint, so every member table is
            read. The query returns the same rows, an index in each member may even be used, and
            the cost grows with the sum of all members instead of with the slice that was asked
            for.
            """,
        HowToFixIt: """
            Compare the bare view column with a value or a range. YEAR(OrderDate) = 2021 becomes
            OrderDate >= '20210101' AND OrderDate < '20220101', and Region + 0 = @r becomes
            Region = @r.
            """,
        Examples:
        [
            new RuleDocExample(
                Title: "A function on the view column reads every member table",
                NoncompliantSql: """
                    CREATE TABLE dbo.Orders2020 (OrderYear INT NOT NULL CHECK (OrderYear = 2020), OrderId INT NOT NULL);
                    CREATE TABLE dbo.Orders2021 (OrderYear INT NOT NULL CHECK (OrderYear = 2021), OrderId INT NOT NULL);
                    CREATE TABLE dbo.Orders2022 (OrderYear INT NOT NULL CHECK (OrderYear = 2022), OrderId INT NOT NULL);
                    GO
                    CREATE VIEW dbo.Orders AS
                    SELECT OrderYear, OrderId FROM dbo.Orders2020
                    UNION ALL
                    SELECT OrderYear, OrderId FROM dbo.Orders2021
                    UNION ALL
                    SELECT OrderYear, OrderId FROM dbo.Orders2022;
                    GO
                    SELECT OrderId
                    FROM dbo.Orders
                    WHERE ABS(OrderYear) = 2021;
                    """,
                NoncompliantExplanation: "ABS(OrderYear) hides the view column from the member constraints, so all three member tables are read.",
                CompliantSql: """
                    SELECT OrderId
                    FROM dbo.Orders
                    WHERE OrderYear = 2021;
                    """,
                CompliantExplanation: "The bare column contradicts the constraints of the 2020 and 2022 members, so only the 2021 member is read."),
        ]);
}
