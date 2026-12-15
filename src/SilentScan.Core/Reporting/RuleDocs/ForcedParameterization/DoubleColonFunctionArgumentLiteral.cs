using SilentScan.Core.Predicates;
using SilentScan.Core.Reporting.Sarif;

namespace SilentScan.Core.Reporting.RuleDocs.ForcedParameterization;

internal static class DoubleColonFunctionArgumentLiteral
{
    public static string RuleId => SarifRuleCatalog.ForcedParameterizationRuleId(ForcedParameterizationFindingKind.DoubleColonFunctionArgumentLiteral);

    public static RuleDocContent Content { get; } = new(
        WhyItMatters: """
            Reported only when the target database has `PARAMETERIZATION FORCED` on. That setting
            replaces literals in ad hoc and dynamic SQL with parameters so that statements
            differing only by value share one plan, but it keeps the arguments of a system table function called as ::function_name(...) as literals.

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
                Title: "A changing value in a :: function call",
                NoncompliantSql: """
                    CREATE PROCEDURE dbo.RunDynamic @FileId INT AS
                    BEGIN
                        DECLARE @sql NVARCHAR(MAX) = N'SELECT NumberReads FROM ::fn_virtualfilestats(1, ' + CAST(@FileId AS NVARCHAR(10)) + N') WHERE DbId = 1';
                        EXEC (@sql);
                    END;
                    """,
                NoncompliantExplanation: "Each distinct @FileId yields a different statement text that forced parameterization leaves as it is, so each one compiles its own plan.",
                CompliantSql: """
                    CREATE PROCEDURE dbo.RunFixed @FileId INT AS
                    BEGIN
                        EXEC sp_executesql N'SELECT NumberReads FROM ::fn_virtualfilestats(1, @f) WHERE DbId = 1', N'@f INT', @f = @FileId;
                    END;
                    """,
                CompliantExplanation: "The statement text stays the same for every value, so one plan serves them all."),
        ]);
}
