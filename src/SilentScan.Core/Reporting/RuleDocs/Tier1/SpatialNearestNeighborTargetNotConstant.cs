using SilentScan.Core.Predicates;
using SilentScan.Core.Reporting.Sarif;

namespace SilentScan.Core.Reporting.RuleDocs.Tier1;

internal static class SpatialNearestNeighborTargetNotConstant
{
    public static string RuleId => SarifRuleCatalog.Tier1RuleId(SargabilityFindingKind.SpatialNearestNeighborTargetNotConstant);

    public static RuleDocContent Content { get; } = new(
        WhyItMatters: """
            A spatial index is read in distance order only when the other point of `STDistance` is a variable or parameter of the column's type, or a
            column of an outer row. A point constructed inline, a string literal or a string variable is none of these, so every row's distance is
            computed and sorted, and adding an `IS NOT NULL` filter does not change that.
            """,
        HowToFixIt: """
            Assign the point to a `geography` or `geometry` variable first, then filter and sort by the distance to the variable.
            """,
        Examples:
        [
            new RuleDocExample(
                Title: "A point built inside the ORDER BY",
                NoncompliantSql: """
                    SELECT TOP (10) Id FROM dbo.Stores
                    ORDER BY Location.STDistance(geography::Point(@Lat, @Lon, 4326));
                    """,
                NoncompliantExplanation: "Every store's distance is computed and sorted.",
                CompliantSql: """
                    DECLARE @here geography = geography::Point(@Lat, @Lon, 4326);
                    SELECT TOP (10) Id FROM dbo.Stores
                    WHERE Location.STDistance(@here) IS NOT NULL
                    ORDER BY Location.STDistance(@here);
                    """,
                CompliantExplanation: "The spatial index returns the nearest stores."),
        ]);
}
