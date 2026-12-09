using SilentScan.Core.Reporting.Sarif;

namespace SilentScan.Core.Reporting.RuleDocs.Predicates;

internal static class OpenXmlAliasDecimalScale
{
    public static string RuleId => SarifRuleCatalog.OpenXmlAliasDecimalScaleRuleId;

    public static RuleDocContent Content { get; } = new(
        WhyItMatters: """
            Below compatibility level 110, OPENXML WITH columns typed as a user-defined alias over decimal lose their scale and are capped at numeric(18, 0). From level 110, the alias type's declared precision and scale are kept.
            """,
        HowToFixIt: """
            Use the built-in decimal(p, s) type directly in the OPENXML WITH clause.
            """,
        Examples:
        [
            new RuleDocExample(
                Title: "OPENXML WITH column using an alias decimal type",
                NoncompliantSql: """
                    CREATE TYPE dbo.MoneyAmount FROM DECIMAL(18, 4);
                    GO
                    SELECT Amt FROM OPENXML(@doc, '/r', 1) WITH (Amt dbo.MoneyAmount);
                    """,
                NoncompliantExplanation: "Truncates fractional digits below level 110 and preserves four decimals from level 110.",
                CompliantSql: """
                    SELECT Amt FROM OPENXML(@doc, '/r', 1) WITH (Amt DECIMAL(18, 4));
                    """,
                CompliantExplanation: "Preserves the declared precision and scale at every compatibility level."),
        ]);
}
