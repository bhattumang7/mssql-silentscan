using SilentScan.Core.Reporting.Sarif;

namespace SilentScan.Core.Reporting.RuleDocs.Predicates;

internal static class XmlExistNullPolarity
{
    public static string RuleId => SarifRuleCatalog.XmlExistNullPolarityRuleId;

    public static RuleDocContent Content { get; } = new(
        WhyItMatters: """
            Comparing .exist(...) to 0 (or <> 1) on a nullable xml column includes NULL rows below compatibility level 110 and excludes them from level 110 onward.
            """,
        HowToFixIt: """
            Write an explicit IS NULL or IS NOT NULL check on the xml column so the row set does not depend on compatibility level.
            """,
        Examples:
        [
            new RuleDocExample(
                Title: "Negative .exist() check on a nullable xml column",
                NoncompliantSql: """
                    ALTER DATABASE CURRENT SET COMPATIBILITY_LEVEL = 100;
                    GO
                    SELECT Id FROM dbo.Documents WHERE Payload.exist('/a') = 0;
                    """,
                NoncompliantExplanation: "Includes rows where Payload is NULL below level 110, but excludes them from level 110.",
                CompliantSql: """
                    ALTER DATABASE CURRENT SET COMPATIBILITY_LEVEL = 100;
                    GO
                    SELECT Id FROM dbo.Documents WHERE Payload IS NOT NULL AND Payload.exist('/a') = 0;
                    """,
                CompliantExplanation: "The predicate returns the same rows at every compatibility level."),
        ]);
}
