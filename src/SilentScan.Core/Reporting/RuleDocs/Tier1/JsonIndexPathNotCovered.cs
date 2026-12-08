using SilentScan.Core.Predicates;
using SilentScan.Core.Reporting.Sarif;

namespace SilentScan.Core.Reporting.RuleDocs.Tier1;

internal static class JsonIndexPathNotCovered
{
    public static string RuleId => SarifRuleCatalog.Tier1RuleId(SargabilityFindingKind.JsonIndexPathNotCovered);

    public static RuleDocContent Content { get; } = new(
        WhyItMatters: """
            A JSON index created with a `FOR` list serves only the listed paths and what lies
            under them. A `JSON_CONTAINS` predicate on any other path cannot use the index, so the
            engine reads every row and parses each document.
            """,
        HowToFixIt: """
            Add the queried path to the `FOR` list of the JSON index, or create the index without a
            `FOR` list so that it covers the whole document.
            """,
        Examples:
        [
            new RuleDocExample(
                Title: "A path the index does not list",
                NoncompliantSql: """
                    CREATE TABLE dbo.Orders (Id INT NOT NULL PRIMARY KEY CLUSTERED, Doc JSON NOT NULL);
                    GO
                    CREATE JSON INDEX IXJ_Orders_Doc ON dbo.Orders (Doc) FOR ('$.customer');
                    GO
                    SELECT Id FROM dbo.Orders WHERE JSON_CONTAINS(Doc, 'open', '$.status') = 1;
                    """,
                NoncompliantExplanation: "$.status is not under any listed path, so every document is parsed.",
                CompliantSql: """
                    CREATE TABLE dbo.Orders (Id INT NOT NULL PRIMARY KEY CLUSTERED, Doc JSON NOT NULL);
                    GO
                    CREATE JSON INDEX IXJ_Orders_Doc ON dbo.Orders (Doc) FOR ('$.customer', '$.status');
                    GO
                    SELECT Id FROM dbo.Orders WHERE JSON_CONTAINS(Doc, 'open', '$.status') = 1;
                    """,
                CompliantExplanation: "The index lists the queried path, so the engine can seek it.",
                RequiresLatestEngine: true),
        ]);
}
