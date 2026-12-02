using SilentScan.Core.Predicates;
using SilentScan.Core.Reporting.Sarif;

namespace SilentScan.Core.Reporting.RuleDocs.ControlFlow;

internal static class IntegerRadiansDegrees
{
    public static string RuleId => SarifRuleCatalog.ControlFlowRiskRuleId(ControlFlowRiskFindingKind.IntegerRadiansDegrees);

    public static RuleDocContent Content { get; } = new(
        WhyItMatters: """
            `RADIANS` and `DEGREES` return the type of their argument, so an integer argument gives an
            integer result: `RADIANS(180)` is 3 and `DEGREES(1)` is 57. The fractional part is dropped
            without an error. A `FLOAT` or a decimal literal such as `180.0` keeps its fraction.
            """,
        HowToFixIt: """
            Convert the argument to `FLOAT` first: `RADIANS(CAST(Angle AS FLOAT))`.
            """,
        Examples:
        [
            new RuleDocExample(
                Title: "Integer angle",
                NoncompliantSql: """
                    CREATE TABLE dbo.Turns (Angle INT NOT NULL);
                    SELECT RADIANS(Angle) FROM dbo.Turns;
                    """,
                NoncompliantExplanation: "Angle is INT, so every result is a whole number.",
                CompliantSql: """
                    SELECT RADIANS(CAST(Angle AS FLOAT)) FROM dbo.Turns;
                    """,
                CompliantExplanation: "The argument is FLOAT, so the result keeps its decimals."),
        ]);
}
