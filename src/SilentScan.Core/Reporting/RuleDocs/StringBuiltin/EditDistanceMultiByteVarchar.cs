using SilentScan.Core.Reporting.Sarif;

namespace SilentScan.Core.Reporting.RuleDocs.StringBuiltin;

internal static class EditDistanceMultiByteVarchar
{
    public static string RuleId => SarifRuleCatalog.EditDistanceMultiByteVarcharRuleId;

    public static RuleDocContent Content { get; } = new(
        WhyItMatters: """
            EDIT_DISTANCE_SIMILARITY always scores varchar arguments on raw bytes without
            converting UTF-8 or DBCS text to characters. EDIT_DISTANCE, JARO_WINKLER_DISTANCE,
            and JARO_WINKLER_SIMILARITY convert UTF-8 varchar to UTF-16, but still score
            non-UTF-8 DBCS varchar collations byte-wise. Multi-byte characters are counted as
            multiple bytes, silently changing the distance or similarity score without any error.
            """,
        HowToFixIt: """
            Cast the multi-byte varchar arguments to NVARCHAR(4000) before calling the function,
            or store the column as NVARCHAR.
            """,
        Examples:
        [
            new RuleDocExample(
                Title: "Scoring UTF-8 varchar with EDIT_DISTANCE_SIMILARITY",
                NoncompliantSql: """
                    SELECT EDIT_DISTANCE_SIMILARITY(a.Name, b.Name)
                    FROM dbo.Customer AS a
                    JOIN dbo.Customer AS b ON a.Id < b.Id;
                    """,
                NoncompliantExplanation: "With a UTF-8 varchar column, multi-byte characters count as multiple bytes in EDIT_DISTANCE_SIMILARITY, lowering the similarity score.",
                CompliantSql: """
                    SELECT EDIT_DISTANCE_SIMILARITY(CAST(a.Name AS NVARCHAR(4000)), CAST(b.Name AS NVARCHAR(4000)))
                    FROM dbo.Customer AS a
                    JOIN dbo.Customer AS b ON a.Id < b.Id;
                    """,
                CompliantExplanation: "Casting to NVARCHAR(MAX) scores the strings by UTF-16 characters."),
        ]);
}
