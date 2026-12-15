using SilentScan.Core.Predicates;
using SilentScan.Core.Reporting.Sarif;

namespace SilentScan.Core.Reporting.RuleDocs.ForcedParameterization;

internal static class TsEqualArgumentLiteral
{
    public static string RuleId => SarifRuleCatalog.ForcedParameterizationRuleId(ForcedParameterizationFindingKind.TsEqualArgumentLiteral);

    public static RuleDocContent Content { get; } = new(
        WhyItMatters: """
            Reported only when the target database has `PARAMETERIZATION FORCED` on. That setting
            replaces literals in ad hoc and dynamic SQL with parameters so that statements
            differing only by value share one plan, but it keeps the arguments of a TSEQUAL call as literals.

            This dynamic SQL string splices a value that changes between executions into that
            position, so every distinct value produces a different statement and compiles its own
            plan. Literals written directly inside a procedure, view, function or trigger are not
            affected: the engine never applies forced parameterization there, and their text does
            not change.
            """,
        HowToFixIt: """
            Pass the value through sp_executesql's parameter list instead of concatenating it.
            """,
        Examples:
        [
            new RuleDocExample(
                Title: "A changing value in a TSEQUAL call",
                NoncompliantSql: """
                    CREATE PROCEDURE dbo.RunDynamic @Stamp BIGINT AS
                    BEGIN
                        DECLARE @sql NVARCHAR(MAX) = N'SELECT Id FROM dbo.Orders WHERE Region = 1 AND TSEQUAL(RowVer, CAST(' + CAST(@Stamp AS NVARCHAR(20)) + N' AS BINARY(8)))';
                        EXEC (@sql);
                    END;
                    """,
                NoncompliantExplanation: "Each distinct @Stamp yields a different statement text that forced parameterization leaves as it is, so each one compiles its own plan.",
                CompliantSql: """
                    CREATE PROCEDURE dbo.RunFixed @Stamp BIGINT AS
                    BEGIN
                        EXEC sp_executesql N'SELECT Id FROM dbo.Orders WHERE Region = 1 AND TSEQUAL(RowVer, CAST(@s AS BINARY(8)))', N'@s BIGINT', @s = @Stamp;
                    END;
                    """,
                CompliantExplanation: "The statement text stays the same for every value, so one plan serves them all."),
        ]);
}
