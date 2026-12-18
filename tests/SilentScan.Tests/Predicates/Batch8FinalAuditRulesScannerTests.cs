using SilentScan.Core.Catalog;
using SilentScan.Core.Parsing;
using SilentScan.Core.Predicates;

namespace SilentScan.Tests.Predicates;

public sealed class Batch8FinalAuditRulesScannerTests
{
    private static IReadOnlyList<ControlFlowRiskFinding> Scan(string sql)
    {
        var result = SqlScriptParser.ParseText("test.sql", sql);
        Assert.False(result.HasErrors, string.Join("; ", result.Errors.Select(e => e.Message)));
        var catalog = CatalogBuilder.Build([result]);
        return ControlFlowRiskScanner.Scan(result, catalog);
    }

    [Theory]
    [InlineData("SELECT DECOMPRESS(0x);", ControlFlowRiskFindingKind.DecompressEmptyBinaryNoError, true)]
    [InlineData("SELECT DECOMPRESS(0x1F8B0800);", ControlFlowRiskFindingKind.DecompressEmptyBinaryNoError, false)]
    [InlineData("SELECT SET_BIT(0x01, 0, 256);", ControlFlowRiskFindingKind.SetBitBinaryCoercesInvalidBit, true)]
    [InlineData("SELECT SET_BIT(0x01, 0, 1);", ControlFlowRiskFindingKind.SetBitBinaryCoercesInvalidBit, false)]
    [InlineData("SELECT ROUND(1.56, 1, NULL);", ControlFlowRiskFindingKind.RoundNullFunctionIgnored, true)]
    [InlineData("SELECT ROUND(1.56, 1, 0);", ControlFlowRiskFindingKind.RoundNullFunctionIgnored, false)]
    [InlineData("SELECT REGEXP_INSTR('abc', 'b', 1, 1, NULL);", ControlFlowRiskFindingKind.RegexpInstrNullReturnOptionIgnored, true)]
    [InlineData("SELECT REGEXP_INSTR('abc', 'b', 1, 1, 0);", ControlFlowRiskFindingKind.RegexpInstrNullReturnOptionIgnored, false)]
    [InlineData("SELECT BASE64_ENCODE(0x4142, NULL);", ControlFlowRiskFindingKind.Base64EncodeNullUrlSafeIgnored, true)]
    [InlineData("SELECT BASE64_ENCODE(0x4142, 0);", ControlFlowRiskFindingKind.Base64EncodeNullUrlSafeIgnored, false)]
    [InlineData("SELECT RADIANS(CAST(1 AS SMALLMONEY));", ControlFlowRiskFindingKind.MoneyOrDecimalAnglePrecisionLoss, true)]
    [InlineData("SELECT DEGREES(CAST(1.5 AS DECIMAL(25, 2)));", ControlFlowRiskFindingKind.MoneyOrDecimalAnglePrecisionLoss, true)]
    [InlineData("SELECT RADIANS(CAST(1 AS FLOAT));", ControlFlowRiskFindingKind.MoneyOrDecimalAnglePrecisionLoss, false)]
    [InlineData("CREATE TABLE dbo.U8 (S VARCHAR(8000) COLLATE Latin1_General_100_CI_AS_SC_UTF8); SELECT LOWER(S) FROM dbo.U8;", ControlFlowRiskFindingKind.ChangeCaseUtf8ExpansionTruncatesToEmpty, true)]
    [InlineData("CREATE TABLE dbo.U8s (S VARCHAR(50) COLLATE Latin1_General_100_CI_AS_SC_UTF8); SELECT LOWER(S) FROM dbo.U8s;", ControlFlowRiskFindingKind.ChangeCaseUtf8ExpansionTruncatesToEmpty, false)]
    [InlineData("SELECT STUFF('abcdef', 2, 3, NULL);", ControlFlowRiskFindingKind.StuffNullReplacementDeletesChars, true)]
    [InlineData("SELECT STUFF('abcdef', 2, 3, '');", ControlFlowRiskFindingKind.StuffNullReplacementDeletesChars, false)]
    [InlineData("SELECT VECTOR_NORMALIZE(CAST('[0,0,0]' AS VECTOR(3)), 'norm2');", ControlFlowRiskFindingKind.VectorZeroNormSilentResult, true)]
    [InlineData("SELECT VECTOR_DISTANCE('cosine', CAST('[0,0]' AS VECTOR(2)), CAST('[1,0]' AS VECTOR(2)));", ControlFlowRiskFindingKind.VectorZeroNormSilentResult, true)]
    [InlineData("SELECT VECTOR_DISTANCE('euclidean', CAST('[0,0]' AS VECTOR(2)), CAST('[1,0]' AS VECTOR(2)));", ControlFlowRiskFindingKind.VectorZeroNormSilentResult, false)]
    [InlineData("SELECT CONVERT(XML, '<!DOCTYPE r><r/>', 2);", ControlFlowRiskFindingKind.ConvertXmlStripsDoctypeDtd, true)]
    [InlineData("SELECT CONVERT(XML, '<r/>', 1);", ControlFlowRiskFindingKind.ConvertXmlStripsDoctypeDtd, false)]
    [InlineData("SELECT BINARY_CHECKSUM(1, NULL);", ControlFlowRiskFindingKind.BinaryChecksumDropsNonComparableOrNull, true)]
    [InlineData("SELECT BINARY_CHECKSUM(1, CAST('<a/>' AS XML));", ControlFlowRiskFindingKind.BinaryChecksumDropsNonComparableOrNull, true)]
    [InlineData("SELECT BINARY_CHECKSUM(1, 2);", ControlFlowRiskFindingKind.BinaryChecksumDropsNonComparableOrNull, false)]
    [InlineData("SELECT TRY_PARSE('14:30' AS TIME);", ControlFlowRiskFindingKind.TryParseAndFormatPitfalls, true)]
    [InlineData("SELECT TRY_PARSE('1.00' AS INT);", ControlFlowRiskFindingKind.TryParseAndFormatPitfalls, true)]
    [InlineData("SELECT TRY_PARSE('(100)' AS INT);", ControlFlowRiskFindingKind.TryParseAndFormatPitfalls, true)]
    [InlineData("SELECT geometry::STGeomFromText('LINESTRING(0 0, 100 100)', 0).STBuffer(1e-10);", ControlFlowRiskFindingKind.SpatialPrecisionAndNoOp, true)]
    [InlineData("SELECT geometry::STGeomFromText('LINESTRING(0 0, 1 0, 1 1)', 0).BufferWithTolerance(100, 50, 0);", ControlFlowRiskFindingKind.SpatialPrecisionAndNoOp, true)]
    [InlineData("ALTER FULLTEXT INDEX ON dbo.Docs SET STOPLIST MyStoplist WITH NO POPULATION;", ControlFlowRiskFindingKind.FullTextSilentWarning, true)]
    public void Batch8Rules_FireWhenConditionHolds(string sql, ControlFlowRiskFindingKind expected, bool fires) =>
        Assert.Equal(fires, Scan(sql).Any(f => f.Kind == expected));

    [Fact]
    public void XmlSchema_DdmNoExpand_FullTextLegacyLob_And_Cursors_Fire()
    {
        const string xsdSql = """
            CREATE XML SCHEMA COLLECTION dbo.S AS N'<xs:schema xmlns:xs="http://www.w3.org/2001/XMLSchema"><xs:simpleType name="T"><xs:restriction base="xs:integer"><xs:pattern value="[0-9]+"/></xs:restriction></xs:simpleType></xs:schema>';
            """;
        Assert.Contains(Scan(xsdSql), f => f.Kind == ControlFlowRiskFindingKind.XmlSchemaFacetWarning);

        const string ddmNoExpandSql = """
            CREATE TABLE dbo.Cust (Id INT NOT NULL PRIMARY KEY, Email VARCHAR(100) MASKED WITH (FUNCTION = 'email()') NULL);
            GO
            CREATE VIEW dbo.V_Cust WITH SCHEMABINDING AS SELECT Id, Email FROM dbo.Cust;
            GO
            SELECT Email FROM dbo.V_Cust WITH (NOEXPAND);
            """;
        Assert.Contains(Scan(ddmNoExpandSql), f => f.Kind == ControlFlowRiskFindingKind.DdmBypassedByIndexedViewNoExpand);

        const string ftLobSql = """
            CREATE TABLE dbo.LobT (Id INT NOT NULL CONSTRAINT PK_LobT PRIMARY KEY, Body TEXT NOT NULL);
            GO
            CREATE FULLTEXT INDEX ON dbo.LobT(Body) KEY INDEX PK_LobT;
            """;
        Assert.Contains(Scan(ftLobSql), f => f.Kind == ControlFlowRiskFindingKind.FullTextSilentWarning);

        const string cursorSql = """
            CREATE TABLE dbo.Ord (Id INT NOT NULL PRIMARY KEY, Name VARCHAR(50) NOT NULL);
            GO
            CREATE TRIGGER dbo.TR_Ord ON dbo.Ord AFTER INSERT AS
            BEGIN
                DECLARE tc CURSOR DYNAMIC FOR SELECT Id FROM inserted;
            END;
            GO
            DECLARE ff CURSOR FAST_FORWARD FOR SELECT Id, Name FROM dbo.Ord ORDER BY Name;
            """;
        var cursorFindings = Scan(cursorSql);
        Assert.Contains(cursorFindings, f => f.Kind == ControlFlowRiskFindingKind.CursorDowngradedByOptionsOrTrigger);
        Assert.Contains(cursorFindings, f => f.Kind == ControlFlowRiskFindingKind.FastForwardCursorTempdbWorktable);
    }
}
