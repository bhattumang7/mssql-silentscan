using SilentScan.Core.Predicates;
using SilentScan.Core.Reporting.Sarif;

namespace SilentScan.Core.Reporting.RuleDocs.ForcedParameterization;

internal static class ArithmeticOperandLiteral
{
    public static string RuleId => SarifRuleCatalog.ForcedParameterizationRuleId(ForcedParameterizationFindingKind.ArithmeticOperandLiteral);

    public static RuleDocContent Content { get; } = new(
        WhyItMatters: """
            Reported only when the target database has `PARAMETERIZATION FORCED` on. That setting
            replaces literals in ad hoc and dynamic SQL with parameters so that statements
            differing only by value share one plan, but it keeps a constant that sits in an arithmetic expression (+, -, *, / or %) as a literal whenever the expression is not already a parameter, so the constant stays in the statement text.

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
                Title: "A changing value in an arithmetic expression",
                NoncompliantSql: """
                    CREATE PROCEDURE dbo.RunDynamic @Delta INT AS
                    BEGIN
                        DECLARE @sql NVARCHAR(MAX) = N'SELECT Id FROM dbo.Orders WHERE Total = Total + ' + CAST(@Delta AS NVARCHAR(10)) + N' AND Region = 1';
                        EXEC (@sql);
                    END;
                    """,
                NoncompliantExplanation: "Each distinct @Delta yields a different statement text, because the engine leaves a constant inside an arithmetic expression as written, so each one compiles its own plan.",
                CompliantSql: """
                    CREATE PROCEDURE dbo.RunFixed @Delta INT AS
                    BEGIN
                        EXEC sp_executesql N'SELECT Id FROM dbo.Orders WHERE Total = Total + @d AND Region = 1', N'@d INT', @d = @Delta;
                    END;
                    """,
                CompliantExplanation: "The statement text stays the same for every value, so one plan serves them all."),
        ]);
}
