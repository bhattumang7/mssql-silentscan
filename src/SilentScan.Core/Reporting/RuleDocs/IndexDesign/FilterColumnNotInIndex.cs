using SilentScan.Core.Predicates;
using SilentScan.Core.Reporting.Sarif;

namespace SilentScan.Core.Reporting.RuleDocs.IndexDesign;

internal static class FilterColumnNotInIndex
{
    public static string RuleId => SarifRuleCatalog.IndexDesignRuleId(IndexDesignFindingKind.FilterColumnNotInIndex);

    public static RuleDocContent Content { get; } = new(
        WhyItMatters: """
            A filtered index can serve a query whose WHERE clause restates its filter. For an
            equality or range filter the engine treats the restated predicate as already satisfied
            by the index's rows, so the filter column need not be stored. An IS NULL test is
            different: when the filtered column is not in the index's key or INCLUDE list, the
            IS NULL test is still evaluated against the base table, and the engine adds a key
            lookup to every query the index serves, defeating the covering benefit a filtered
            index exists for.

            This finding only fires when the filter's own definition text reparses cleanly - a
            filter this pass cannot parse is left unanalyzed rather than guessed at, the same
            "never guess" discipline the sibling `duplicate-index`/`subsumed-index` rules already
            apply to an unfiltered index's own key/INCLUDE comparison.
            """,
        HowToFixIt: """
            Add the IS NULL filter column(s) to the index's key or INCLUDE list.
            """,
        Examples:
        [
            new RuleDocExample(
                Title: "A filtered index whose IS NULL filter column isn't carried by the index itself",
                NoncompliantSql: """
                    CREATE TABLE dbo.Orders (CustomerId INT NOT NULL, RemovedAt DATETIME NULL);
                    CREATE NONCLUSTERED INDEX IX_Orders_Live
                        ON dbo.Orders (CustomerId)
                        WHERE RemovedAt IS NULL;
                    """,
                NoncompliantExplanation: "The filter tests RemovedAt IS NULL, but the index only carries CustomerId - RemovedAt is neither a key column nor an INCLUDE column, so the IS NULL test is still evaluated against the base table and every query using the index gets a key lookup.",
                CompliantSql: """
                    CREATE TABLE dbo.Orders (CustomerId INT NOT NULL, RemovedAt DATETIME NULL);
                    CREATE NONCLUSTERED INDEX IX_Orders_Live
                        ON dbo.Orders (CustomerId)
                        INCLUDE (RemovedAt)
                        WHERE RemovedAt IS NULL;
                    """,
                CompliantExplanation: "RemovedAt is now carried by the index as an INCLUDE column, so the IS NULL test is answered from the index without a key lookup."),
        ]);
}
