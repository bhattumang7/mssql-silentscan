using SilentScan.Core.Predicates;
using SilentScan.Core.Reporting.Sarif;

namespace SilentScan.Core.Reporting.RuleDocs.QueryAntiPattern;

internal static class TableVariableInFunctionEstimate
{
    public static string RuleId => SarifRuleCatalog.QueryAntiPatternRuleId(QueryAntiPatternFindingKind.TableVariableInFunctionEstimate);

    public static RuleDocContent Content { get; } = new(
        WhyItMatters: """
            From compatibility level 150 a procedure waits until a table variable is filled before it
            compiles the statements reading it. A multi-statement table function does not: its table
            variables are still estimated at one row, so joins to them are planned for one row.
            """,
        HowToFixIt: """
            Rewrite the function as an inline table function, or move the work to a procedure that
            can use a temporary table.
            """,
        Examples:
        [
            new RuleDocExample(
                Title: "Joining a table variable inside a table function",
                NoncompliantSql: """
                    CREATE FUNCTION dbo.OpenOrders() RETURNS @r TABLE (Id INT) AS
                    BEGIN
                        DECLARE @t TABLE (Id INT);
                        INSERT INTO @t SELECT Id FROM dbo.Orders WHERE IsOpen = 1;
                        INSERT INTO @r SELECT o.Id FROM dbo.Orders AS o JOIN @t AS t ON t.Id = o.Id;
                        RETURN;
                    END;
                    """,
                NoncompliantExplanation: "@t is estimated at one row however many it holds.",
                CompliantSql: """
                    CREATE FUNCTION dbo.OpenOrders() RETURNS TABLE AS
                    RETURN SELECT Id FROM dbo.Orders WHERE IsOpen = 1;
                    """,
                CompliantExplanation: "The query is planned together with the caller from real statistics."),
        ]);
}
