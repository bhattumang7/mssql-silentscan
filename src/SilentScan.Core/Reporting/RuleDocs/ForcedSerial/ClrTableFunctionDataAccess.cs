using SilentScan.Core.Predicates;
using SilentScan.Core.Reporting.Sarif;

namespace SilentScan.Core.Reporting.RuleDocs.ForcedSerial;

internal static class ClrTableFunctionDataAccess
{
    public static string RuleId => SarifRuleCatalog.ForcedSerialRuleId(ForcedSerialFindingKind.ClrTableFunctionDataAccess);

    public static RuleDocContent Content { get; } = new(
        WhyItMatters: """
            A CLR table-valued function declared with `DataAccess` or `SystemDataAccess` keeps every statement that
            reads it on one core, including the joins and aggregates around it.
            """,
        HowToFixIt: """
            Drop the data access declaration when the function does not use the context connection, or load the
            function result into a temporary table and query that.
            """,
        Examples:
        [
            new RuleDocExample(
                Title: "Joining a large table to a CLR function that reads data",
                NoncompliantSql: """
                    SELECT COUNT(*) FROM dbo.Orders o JOIN dbo.ReadingFunction(10) f ON f.n = o.Id;
                    """,
                NoncompliantExplanation: "The whole statement is serial.",
                CompliantSql: """
                    CREATE TABLE #f (n INT);
                    INSERT INTO #f SELECT n FROM dbo.ReadingFunction(10);
                    SELECT COUNT(*) FROM dbo.Orders o JOIN #f f ON f.n = o.Id;
                    """,
                CompliantExplanation: "The join can run in parallel."),
        ]);
}
