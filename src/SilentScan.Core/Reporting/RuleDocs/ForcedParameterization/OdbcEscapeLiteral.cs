using SilentScan.Core.Predicates;
using SilentScan.Core.Reporting.Sarif;

namespace SilentScan.Core.Reporting.RuleDocs.ForcedParameterization;

internal static class OdbcEscapeLiteral
{
    public static string RuleId => SarifRuleCatalog.ForcedParameterizationRuleId(ForcedParameterizationFindingKind.OdbcEscapeLiteral);

    public static RuleDocContent Content { get; } = new(
        WhyItMatters: """
            Reported only when the target database has `PARAMETERIZATION FORCED` on. That setting
            replaces literals in ad hoc and dynamic SQL with parameters so that statements
            differing only by value share one plan, but it keeps an ODBC escape literal such as
            `{d '2020-01-01'}` or `{ts '2020-01-01 00:00:00'}` in the statement text.

            This dynamic SQL string splices a value that changes between executions into that
            literal, so every distinct value produces a different statement and compiles its own
            plan.
            """,
        HowToFixIt: """
            Pass the value as a typed parameter of sp_executesql instead of splicing it into an ODBC escape literal.
            """,
        Examples:
        [
            new RuleDocExample(
                Title: "A changing value spliced into an ODBC date literal",
                NoncompliantSql: """
                    CREATE PROCEDURE dbo.RunDynamic @Day DATE AS
                    BEGIN
                        DECLARE @sql NVARCHAR(MAX) = N'SELECT Id FROM dbo.Orders WHERE CreatedAt >= {d ''' + CONVERT(NVARCHAR(10), @Day, 23) + N'''}';
                        EXEC (@sql);
                    END;
                    """,
                NoncompliantExplanation: "Each distinct day yields a different statement text that forced parameterization leaves as it is.",
                CompliantSql: """
                    CREATE PROCEDURE dbo.RunFixed @Day DATE AS
                    BEGIN
                        EXEC sys.sp_executesql N'SELECT Id FROM dbo.Orders WHERE CreatedAt >= @Day', N'@Day DATE', @Day = @Day;
                    END;
                    """,
                CompliantExplanation: "The statement text never changes, so one plan serves every day."),
        ]);
}
