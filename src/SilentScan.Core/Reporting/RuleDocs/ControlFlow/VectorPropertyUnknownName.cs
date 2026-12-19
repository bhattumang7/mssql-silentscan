using SilentScan.Core.Predicates;
using SilentScan.Core.Reporting.Sarif;

namespace SilentScan.Core.Reporting.RuleDocs.ControlFlow;

internal static class VectorPropertyUnknownName
{
    public static string RuleId => SarifRuleCatalog.ControlFlowRiskRuleId(ControlFlowRiskFindingKind.VectorPropertyUnknownName);

    public static RuleDocContent Content { get; } = new(
        WhyItMatters: """
            `VECTORPROPERTY` returns `NULL` for a misspelled property name.
            """,
        HowToFixIt: """
            Use `'BaseType'` or `'Dimensions'`.
            """,
        Examples:
        [
            new RuleDocExample(
                Title: "Misspelled property",
                NoncompliantSql: """
                    DECLARE @v VECTOR(3) = '[1,2,3]';
                    SELECT VECTORPROPERTY(@v, 'Dimension');
                    """,
                NoncompliantExplanation: "Returns NULL.",
                CompliantSql: """
                    DECLARE @v VECTOR(3) = '[1,2,3]';
                    SELECT VECTORPROPERTY(@v, 'Dimensions');
                    """,
                CompliantExplanation: "Returns 3."),
        ]);
}
