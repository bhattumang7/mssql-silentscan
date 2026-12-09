using SilentScan.Core.Predicates;
using SilentScan.Core.Reporting.Sarif;

namespace SilentScan.Core.Reporting.RuleDocs.QueryAntiPattern;

internal static class TempTableCacheDefeatedByDdl
{
    public static string RuleId => SarifRuleCatalog.QueryAntiPatternRuleId(QueryAntiPatternFindingKind.TempTableCacheDefeatedByDdl);

    public static RuleDocContent Content { get; } = new(
        WhyItMatters: """
            A procedure keeps its local temporary table between executions so it does not have to create it again.
            Creating an index or altering the table after CREATE TABLE stops that: the table is dropped and created on every
            execution.
            """,
        HowToFixIt: """
            Declare the indexes and constraints inside CREATE TABLE instead of adding them afterwards.
            """,
        Examples:
        [
            new RuleDocExample(
                Title: "Indexes added after CREATE TABLE",
                NoncompliantSql: """
                    CREATE PROCEDURE dbo.LoadWork AS
                    BEGIN
                        CREATE TABLE #Work (A INT, B INT);
                        CREATE INDEX IX_A ON #Work (A);
                        CREATE INDEX IX_B ON #Work (B);
                    END
                    """,
                NoncompliantExplanation: "#Work is created from scratch on every execution.",
                CompliantSql: """
                    CREATE PROCEDURE dbo.LoadWork AS
                    BEGIN
                        CREATE TABLE #Work (A INT, B INT, INDEX IX_A (A), INDEX IX_B (B));
                    END
                    """,
                CompliantExplanation: "Inline indexes leave the table cacheable."),
        ]);
}
