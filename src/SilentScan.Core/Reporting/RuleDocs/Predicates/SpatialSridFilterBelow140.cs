using SilentScan.Core.Reporting.Sarif;

namespace SilentScan.Core.Reporting.RuleDocs.Predicates;

internal static class SpatialSridFilterBelow140
{
    public static string RuleId => SarifRuleCatalog.SpatialSridFilterBelow140RuleId;

    public static RuleDocContent Content { get; } = new(
        WhyItMatters: """
            Below compatibility level 140 (without query optimizer hotfixes), the spatial secondary filter converts both spatial values to varbinary(max) per row to compare SRIDs instead of using a direct SRID check.
            """,
        HowToFixIt: """
            Raise the database compatibility level to 140+ or enable query optimizer hotfixes.
            """,
        Examples:
        [
            new RuleDocExample(
                Title: "Spatial method filter below compatibility level 140",
                NoncompliantSql: """
                    ALTER DATABASE CURRENT SET COMPATIBILITY_LEVEL = 130;
                    GO
                    SELECT Id FROM dbo.Shapes WHERE Geo.STIntersects(@box) = 1;
                    """,
                NoncompliantExplanation: "Adds a per-row varbinary(max) conversion to check SRID.",
                CompliantSql: """
                    ALTER DATABASE CURRENT SET COMPATIBILITY_LEVEL = 140;
                    GO
                    SELECT Id FROM dbo.Shapes WHERE Geo.STIntersects(@box) = 1;
                    """,
                CompliantExplanation: "Uses a direct SRID comparison without varbinary(max) conversion."),
        ]);
}
