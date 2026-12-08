using SilentScan.Core.Predicates;
using SilentScan.Core.Reporting.Sarif;

namespace SilentScan.Core.Reporting.RuleDocs.Tier1;

internal static class SpatialIndexBypassed
{
    public static string RuleId => SarifRuleCatalog.Tier1RuleId(SargabilityFindingKind.SpatialIndexBypassed);

    public static RuleDocContent Content { get; } = new(
        WhyItMatters: """
            SQL Server uses a spatial index only when a spatial method comes first in the
            comparison and is compared in a form it recognises: STContains, STEquals,
            STIntersects, STOverlaps, STTouches or STWithin equal to 1, or STDistance below a
            limit. A predicate that asks the same question another way, such as 1 =
            Location.STIntersects(@area), comparing the result with <> 0, or testing
            STDisjoint = 0, returns the same rows but evaluates the method for every row of
            the table.
            """,
        HowToFixIt: """
            Write the method first and compare it in the recognised form. 1 =
            Location.STWithin(@area) becomes Location.STWithin(@area) = 1, and
            Location.STDisjoint(@area) = 0 becomes Location.STIntersects(@area) = 1.
            """,
        Examples:
        [
            new RuleDocExample(
                Title: "STDisjoint = 0 does not use the spatial index",
                NoncompliantSql: """
                    CREATE TABLE dbo.Sites (SiteId INT NOT NULL PRIMARY KEY, Location GEOMETRY NOT NULL);
                    CREATE SPATIAL INDEX SIX_Sites ON dbo.Sites (Location)
                        USING GEOMETRY_AUTO_GRID WITH (BOUNDING_BOX = (0, 0, 100, 100));
                    GO
                    CREATE PROCEDURE dbo.SitesInArea @area GEOMETRY AS
                    SELECT SiteId
                    FROM dbo.Sites
                    WHERE Location.STDisjoint(@area) = 0;
                    """,
                NoncompliantExplanation: "STDisjoint is not a method the spatial index serves, so every row is tested.",
                CompliantSql: """
                    CREATE PROCEDURE dbo.SitesInArea @area GEOMETRY AS
                    SELECT SiteId
                    FROM dbo.Sites
                    WHERE Location.STIntersects(@area) = 1;
                    """,
                CompliantExplanation: "STIntersects = 1 asks the same question and the spatial index finds the candidate rows."),
        ]);
}
