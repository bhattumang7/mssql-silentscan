using SilentScan.Core.Predicates;
using SilentScan.Core.Reporting.Sarif;

namespace SilentScan.Core.Reporting.RuleDocs.ForcedParameterization;

internal static class UnionHintLiteral
{
    public static string RuleId => SarifRuleCatalog.ForcedParameterizationRuleId(ForcedParameterizationFindingKind.UnionHintLiteral);

    public static RuleDocContent Content { get; } = new(
        WhyItMatters: """
            Reported only when the target database has `PARAMETERIZATION FORCED` on. That setting
            replaces literals in ad hoc and dynamic SQL with parameters so that statements
            differing only by value share one plan, but it skips a whole statement
            that carries a HASH, MERGE or CONCAT UNION hint.

            This dynamic SQL string splices a value that changes between executions into such a
            statement, so every distinct value produces a different statement and compiles its own
            plan. Literals written directly inside a procedure, view, function or trigger are not
            affected: the engine never applies forced parameterization there, and their text does
            not change.
            """,
        HowToFixIt: """
            Remove the union hint, or pass the value as a parameter through sp_executesql.
            """,
        Examples:
        [
            new RuleDocExample(
                Title: "A changing value in a statement with a union hint",
                NoncompliantSql: """
                    CREATE PROCEDURE dbo.RunDynamic @Value INT AS
                    BEGIN
                        DECLARE @sql NVARCHAR(MAX) = N'SELECT Id FROM dbo.Customers WHERE Region = ' + CAST(@Value AS NVARCHAR(10)) + N' UNION SELECT Id FROM dbo.Prospects OPTION (HASH UNION)';
                        EXEC (@sql);
                    END;
                    """,
                NoncompliantExplanation: "Each distinct @Value yields a different statement text that forced parameterization leaves as it is, so each one compiles its own plan.",
                CompliantSql: """
                    CREATE PROCEDURE dbo.RunFixed @Value INT AS
                    BEGIN
                        EXEC sp_executesql N'SELECT Id FROM dbo.Customers WHERE Region = @r UNION SELECT Id FROM dbo.Prospects OPTION (HASH UNION)', N'@r INT', @r = @Value;
                    END;
                    """,
                CompliantExplanation: "The statement text stays the same for every value, so one plan serves them all."),
        ]);
}
