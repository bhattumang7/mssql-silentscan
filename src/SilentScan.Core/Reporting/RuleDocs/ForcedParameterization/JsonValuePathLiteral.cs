using SilentScan.Core.Predicates;
using SilentScan.Core.Reporting.Sarif;

namespace SilentScan.Core.Reporting.RuleDocs.ForcedParameterization;

internal static class JsonValuePathLiteral
{
    public static string RuleId => SarifRuleCatalog.ForcedParameterizationRuleId(ForcedParameterizationFindingKind.JsonValuePathLiteral);

    public static RuleDocContent Content { get; } = new(
        WhyItMatters: """
            Forced parameterization leaves the path of `JSON_VALUE` in the statement text, so every distinct path
            adds a plan to the cache.
            """,
        HowToFixIt: """
            Write the path as a fixed literal.
            """,
        Examples:
        [
            new RuleDocExample(
                Title: "Spliced path",
                NoncompliantSql: """
                    DECLARE @sql nvarchar(max) = CONCAT(N'SELECT Id FROM dbo.T WHERE JSON_VALUE(D, QUOTED) = 1;', @name);
                    EXEC (@sql);
                    """,
                NoncompliantExplanation: "One plan is compiled for each name.",
                CompliantSql: """
                    SELECT Id FROM dbo.T WHERE JSON_VALUE(D, '$.name') = 'x';
                    """,
                CompliantExplanation: "The statement text does not change."),
        ]);
}
