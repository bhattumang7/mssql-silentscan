using SilentScan.Core.Reporting.Sarif;

namespace SilentScan.Core.Reporting.RuleDocs.Predicates;

internal static class MergeActionCollation
{
    public static string RuleId => SarifRuleCatalog.MergeActionCollationRuleId;

    public static RuleDocContent Content { get; } = new(
        WhyItMatters: """
            In a database whose default collation differs from the server catalog collation, MERGE OUTPUT $action uses the catalog collation below compatibility level 120 and the database collation from level 120.
            """,
        HowToFixIt: """
            Apply an explicit COLLATE clause when comparing or storing $action.
            """,
        Examples:
        [
            new RuleDocExample(
                Title: "MERGE OUTPUT $action with differing catalog and database collations",
                NoncompliantSql: """
                    MERGE dbo.Target AS t
                    USING dbo.Source AS s ON t.Id = s.Id
                    WHEN MATCHED THEN UPDATE SET t.Val = s.Val
                    OUTPUT $action;
                    """,
                NoncompliantExplanation: "Uses the catalog collation below level 120 and the database collation from level 120.",
                CompliantSql: """
                    MERGE dbo.Target AS t
                    USING dbo.Source AS s ON t.Id = s.Id
                    WHEN MATCHED THEN UPDATE SET t.Val = s.Val
                    OUTPUT $action COLLATE DATABASE_DEFAULT;
                    """,
                CompliantExplanation: "Explicitly pins the collation of $action across compatibility levels."),
        ]);
}
