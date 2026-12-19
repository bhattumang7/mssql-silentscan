using SilentScan.Core.Predicates;
using SilentScan.Core.Reporting.Sarif;

namespace SilentScan.Core.Reporting.RuleDocs.ControlFlow;

internal static class Utf8ColumnComparedWithCodePageLiteral
{
    public static string RuleId => SarifRuleCatalog.ControlFlowRiskRuleId(ControlFlowRiskFindingKind.Utf8ColumnComparedWithCodePageLiteral);

    public static RuleDocContent Content { get; } = new(
        WhyItMatters: """
            The literal is relabelled with the UTF-8 collation without being converted, so rows that hold the same text are not found.
            """,
        HowToFixIt: """
            Write the literal as `N'...'`, or compare with a variable.
            """,
        Examples:
        [
            new RuleDocExample(
                Title: "Accented literal",
                NoncompliantSql: """
                    SELECT * FROM dbo.People WHERE Name = 'René';
                    """,
                NoncompliantExplanation: "No row is returned.",
                CompliantSql: """
                    DECLARE @n varchar(20) = 'René';
                    SELECT * FROM dbo.People WHERE Name = @n;
                    """,
                CompliantExplanation: "The row is found."),
        ]);
}
