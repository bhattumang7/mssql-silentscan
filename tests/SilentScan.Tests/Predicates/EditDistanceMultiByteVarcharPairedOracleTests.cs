using SilentScan.Core.Predicates;
using SilentScan.Tests.Support;

namespace SilentScan.Tests.Predicates;

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.EditDistanceMultiByteVarcharRuleId)]
public sealed class EditDistanceMultiByteVarcharPairedOracleTests : RuleOracle
{
    private const string Setup = """
        ALTER DATABASE SCOPED CONFIGURATION SET PREVIEW_FEATURES = ON;
        GO
        CREATE TABLE dbo.T (
            UtfA VARCHAR(20) COLLATE Latin1_General_100_CI_AS_SC_UTF8 NOT NULL,
            UtfB VARCHAR(20) COLLATE Latin1_General_100_CI_AS_SC_UTF8 NOT NULL,
            DbcsA VARCHAR(20) COLLATE Japanese_CI_AS NOT NULL,
            DbcsB VARCHAR(20) COLLATE Japanese_CI_AS NOT NULL,
            SbA VARCHAR(20) COLLATE Latin1_General_CI_AS NOT NULL,
            SbB VARCHAR(20) COLLATE Latin1_General_CI_AS NOT NULL
        );
        GO
        INSERT INTO dbo.T (UtfA, UtfB, DbcsA, DbcsB, SbA, SbB)
        VALUES (N'café', N'cafe', NCHAR(0x3042), NCHAR(0x304B), 'café', 'cafe'),
               (N'café', N'cafe', NCHAR(0x3042), NCHAR(0x6F22), 'café', 'cafe');
        GO
        """;

    private const string SimilarityUtf8 = "similarity-utf8-varchar";

    private const string DbcsVarchar = "dbcs-varchar";

    protected override IReadOnlyList<string> ScannerOnlyForms { get; } = [StatementForms.Procedure, StatementForms.View];

    protected override IReadOnlyList<Func<IFinding, IFinding>> ClaimMutations { get; } =
    [
        finding => ((EditDistanceMultiByteVarcharFinding)finding) with { UnicodeCallText = ((EditDistanceMultiByteVarcharFinding)finding).CallText },
    ];

    protected override IReadOnlyList<OracleCase> FiringCases { get; } =
    [
        new(SimilarityUtf8, Setup, "SELECT EDIT_DISTANCE_SIMILARITY(UtfA, UtfB) AS Score FROM dbo.T;", "utf8-varchar-similarity"),
        new(DbcsVarchar, Setup, "SELECT EDIT_DISTANCE(DbcsA, DbcsB) AS Score FROM dbo.T;", "dbcs-varchar-edit-distance"),
        new("dbcs-jaro-winkler-distance", Setup, "SELECT JARO_WINKLER_DISTANCE(DbcsA, DbcsB) AS Score FROM dbo.T;", "dbcs-varchar-jaro-winkler"),
        new("dbcs-jaro-winkler-similarity", Setup, "SELECT JARO_WINKLER_SIMILARITY(DbcsA, DbcsB) AS Score FROM dbo.T;", "dbcs-varchar-jaro-winkler"),
    ];

    protected override IReadOnlyList<SilentCase> SilentCases { get; } =
    [
        new(new("edit-distance-utf8-varchar", Setup, "SELECT EDIT_DISTANCE(UtfA, UtfB) AS Score FROM dbo.T;", "utf8-converted-to-utf16"), SimilarityUtf8,
            f => ((EditDistanceMultiByteVarcharFinding)f) with { FunctionName = "EDIT_DISTANCE", CallText = "EDIT_DISTANCE(UtfA, UtfB)", UnicodeCallText = "EDIT_DISTANCE(CAST(UtfA AS NVARCHAR(4000)), CAST(UtfB AS NVARCHAR(4000)))" }),
        new(new("jaro-winkler-utf8-varchar", Setup, "SELECT JARO_WINKLER_DISTANCE(UtfA, UtfB) AS Score FROM dbo.T;", "utf8-converted-to-utf16"), DbcsVarchar,
            f => ((EditDistanceMultiByteVarcharFinding)f) with { FunctionName = "JARO_WINKLER_DISTANCE", CallText = "JARO_WINKLER_DISTANCE(UtfA, UtfB)", UnicodeCallText = "JARO_WINKLER_DISTANCE(CAST(UtfA AS NVARCHAR(4000)), CAST(UtfB AS NVARCHAR(4000)))" }),
        new(new("single-byte-varchar", Setup, "SELECT EDIT_DISTANCE_SIMILARITY(SbA, SbB) AS Score FROM dbo.T;", "single-byte-codepage"), SimilarityUtf8,
            f => ((EditDistanceMultiByteVarcharFinding)f) with { ColumnName = "SbA", CollationName = "Latin1_General_CI_AS", CallText = "EDIT_DISTANCE_SIMILARITY(SbA, SbB)", UnicodeCallText = "EDIT_DISTANCE_SIMILARITY(CAST(SbA AS NVARCHAR(4000)), CAST(SbB AS NVARCHAR(4000)))" }),
    ];
}
