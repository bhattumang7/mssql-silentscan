using SilentScan.Core.Predicates;
using SilentScan.Core.Reporting.Sarif;

namespace SilentScan.Core.Reporting.RuleDocs.Tier1;

internal static class SpatialNearestNeighborNotIndexed
{
    public static string RuleId => SarifRuleCatalog.Tier1RuleId(SargabilityFindingKind.SpatialNearestNeighborNotIndexed);

    public static RuleDocContent Content { get; } = new(
        WhyItMatters: """
            SQL Server can answer a nearest-neighbour query by reading a spatial index outwards
            from a point and stopping once TOP is satisfied. It does so only for TOP with an
            ascending ORDER BY on STDistance to a variable or parameter, and only when the WHERE clause rules out a NULL
            distance. Without that condition the distance is computed for every row of the
            table and the whole set is sorted to keep a few rows.
            """,
        HowToFixIt: """
            Add the distance expression to the WHERE clause, for example
            WHERE Location.STDistance(@from) IS NOT NULL. Rows whose distance is NULL, which
            otherwise sort first, are then left out.
            """,
        Examples:
        [
            new RuleDocExample(
                Title: "The nearest sites are found by sorting every site",
                NoncompliantSql: """
                    CREATE TABLE dbo.Sites (SiteId INT NOT NULL PRIMARY KEY, Location GEOMETRY NOT NULL);
                    CREATE SPATIAL INDEX SIX_Sites ON dbo.Sites (Location)
                        USING GEOMETRY_AUTO_GRID WITH (BOUNDING_BOX = (0, 0, 100, 100));
                    GO
                    CREATE PROCEDURE dbo.NearestSites @from GEOMETRY AS
                    SELECT TOP (5) SiteId
                    FROM dbo.Sites
                    ORDER BY Location.STDistance(@from);
                    """,
                NoncompliantExplanation: "Nothing rules out a NULL distance, so the spatial index is not used.",
                CompliantSql: """
                    CREATE PROCEDURE dbo.NearestSites @from GEOMETRY AS
                    SELECT TOP (5) SiteId
                    FROM dbo.Sites
                    WHERE Location.STDistance(@from) IS NOT NULL
                    ORDER BY Location.STDistance(@from);
                    """,
                CompliantExplanation: "The spatial index is read outwards from the point until five rows are found."),
        ]);
}
