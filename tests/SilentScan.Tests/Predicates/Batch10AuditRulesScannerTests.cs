using SilentScan.Core.Catalog;
using SilentScan.Core.Parsing;
using SilentScan.Core.Predicates;

namespace SilentScan.Tests.Predicates;

public sealed class Batch10AuditRulesScannerTests
{
    private static IReadOnlyList<ControlFlowRiskFinding> Scan(string sql)
    {
        var result = SqlScriptParser.ParseText("test.sql", sql);
        Assert.False(result.HasErrors, string.Join("; ", result.Errors.Select(e => e.Message)));
        var catalog = CatalogBuilder.Build([result]);
        return ControlFlowRiskScanner.Scan(result, catalog);
    }

    private const string OutputProc = "CREATE PROCEDURE dbo.p_out @o INT OUTPUT AS SET @o = 42;\nGO\n";

    private const string WideTable = "CREATE TABLE dbo.Wide (a INT, b INT, c INT, d INT, e INT, f INT, g INT, h INT, i INT, j INT);\nGO\n";

    [Theory]
    [InlineData(OutputProc + "DECLARE @v INT = 1; EXEC dbo.p_out @v;", ControlFlowRiskFindingKind.ProcOutputKeywordOmitted, true)]
    [InlineData(OutputProc + "DECLARE @v INT = 1; EXEC dbo.p_out @o = @v;", ControlFlowRiskFindingKind.ProcOutputKeywordOmitted, true)]
    [InlineData(OutputProc + "DECLARE @v INT = 1; EXEC dbo.p_out @v OUTPUT;", ControlFlowRiskFindingKind.ProcOutputKeywordOmitted, false)]
    [InlineData(OutputProc + "EXEC dbo.p_out 5;", ControlFlowRiskFindingKind.ProcOutputKeywordOmitted, false)]
    [InlineData("DECLARE @x INT = 1; EXEC sp_executesql N'SET @o = 42', N'@o INT OUTPUT', @o = @x;", ControlFlowRiskFindingKind.ProcOutputKeywordOmitted, true)]
    [InlineData("DECLARE @x INT = 1; EXEC sp_executesql N'SET @o = 42', N'@o INT OUTPUT', @x;", ControlFlowRiskFindingKind.ProcOutputKeywordOmitted, true)]
    [InlineData("DECLARE @x INT = 1; EXEC sp_executesql N'SET @o = 42', N'@o INT OUTPUT', @o = @x OUTPUT;", ControlFlowRiskFindingKind.ProcOutputKeywordOmitted, false)]
    [InlineData("DECLARE @x INT = 1; EXEC sp_executesql N'SELECT @i', N'@i INT', @i = @x;", ControlFlowRiskFindingKind.ProcOutputKeywordOmitted, false)]
    [InlineData(WideTable + "CREATE TRIGGER dbo.tr ON dbo.Wide AFTER UPDATE AS IF (COLUMNS_UPDATED() & 1) > 0 SELECT 1;", ControlFlowRiskFindingKind.ColumnsUpdatedIntegerConversion, true)]
    [InlineData(WideTable + "CREATE TRIGGER dbo.tr ON dbo.Wide AFTER UPDATE AS SELECT CAST(COLUMNS_UPDATED() AS INT);", ControlFlowRiskFindingKind.ColumnsUpdatedIntegerConversion, true)]
    [InlineData(WideTable + "CREATE TRIGGER dbo.tr ON dbo.Wide AFTER UPDATE AS IF COLUMNS_UPDATED() = 3 SELECT 1;", ControlFlowRiskFindingKind.ColumnsUpdatedIntegerConversion, true)]
    [InlineData(WideTable + "CREATE TRIGGER dbo.tr ON dbo.Wide AFTER UPDATE AS IF (SUBSTRING(COLUMNS_UPDATED(), 1, 1) & 1) > 0 SELECT 1;", ControlFlowRiskFindingKind.ColumnsUpdatedIntegerConversion, false)]
    [InlineData("CREATE TABLE dbo.Narrow (a INT, b INT);\nGO\nCREATE TRIGGER dbo.tr ON dbo.Narrow AFTER UPDATE AS IF (COLUMNS_UPDATED() & 1) > 0 SELECT 1;", ControlFlowRiskFindingKind.ColumnsUpdatedIntegerConversion, false)]
    [InlineData("CREATE TABLE dbo.Cards (Id INT, Enc VARBINARY(100) NULL);\nGO\nUPDATE dbo.Cards SET Enc = ENCRYPTBYKEY(KEY_GUID('k'), N'x');", ControlFlowRiskFindingKind.CryptoFunctionNullOverwritesColumn, true)]
    [InlineData("CREATE TABLE dbo.Cards (Id INT, Enc VARBINARY(100) NOT NULL);\nGO\nUPDATE dbo.Cards SET Enc = ENCRYPTBYKEY(KEY_GUID('k'), N'x');", ControlFlowRiskFindingKind.CryptoFunctionNullOverwritesColumn, false)]
    [InlineData("CREATE TABLE dbo.Cards (Id INT, Enc VARBINARY(100) NULL);\nGO\nUPDATE dbo.Cards SET Enc = ISNULL(ENCRYPTBYKEY(KEY_GUID('k'), N'x'), Enc);", ControlFlowRiskFindingKind.CryptoFunctionNullOverwritesColumn, false)]
    [InlineData("GRANT ALL ON OBJECT::dbo.T TO u;", ControlFlowRiskFindingKind.PermissionAllIsNotEveryPermission, true)]
    [InlineData("DENY ALL ON OBJECT::dbo.T TO u;", ControlFlowRiskFindingKind.PermissionAllIsNotEveryPermission, true)]
    [InlineData("REVOKE ALL ON OBJECT::dbo.T FROM u;", ControlFlowRiskFindingKind.PermissionAllIsNotEveryPermission, true)]
    [InlineData("GRANT SELECT ON OBJECT::dbo.T TO u;", ControlFlowRiskFindingKind.PermissionAllIsNotEveryPermission, false)]
    [InlineData("CREATE SEQUENCE dbo.s AS INT CACHE 1;", ControlFlowRiskFindingKind.SequenceCacheOneBecomesNoCache, true)]
    [InlineData("ALTER SEQUENCE dbo.s CACHE 1;", ControlFlowRiskFindingKind.SequenceCacheOneBecomesNoCache, true)]
    [InlineData("CREATE SEQUENCE dbo.s AS INT CACHE 50;", ControlFlowRiskFindingKind.SequenceCacheOneBecomesNoCache, false)]
    [InlineData("CREATE SEQUENCE dbo.s AS INT NO CACHE;", ControlFlowRiskFindingKind.SequenceCacheOneBecomesNoCache, false)]
    [InlineData("CREATE TABLE dbo.Sw (a INT);\nCREATE TABLE dbo.Sw2 (a INT);\nGO\nALTER TABLE dbo.Sw SWITCH PARTITION 1 TO dbo.Sw2;", ControlFlowRiskFindingKind.PartitioningDdlWarning, true)]
    [InlineData("CREATE TABLE dbo.Sw (a INT);\nCREATE TABLE dbo.Sw2 (a INT);\nGO\nALTER TABLE dbo.Sw SWITCH TO dbo.Sw2;", ControlFlowRiskFindingKind.PartitioningDdlWarning, false)]
    public void Batch10Rules_FireWhenConditionHolds(string sql, ControlFlowRiskFindingKind expected, bool fires) =>
        Assert.Equal(fires, Scan(sql).Any(f => f.Kind == expected));
}
