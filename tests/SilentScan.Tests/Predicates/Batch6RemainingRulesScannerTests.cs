using SilentScan.Core.Catalog;
using SilentScan.Core.Parsing;
using SilentScan.Core.Predicates;

namespace SilentScan.Tests.Predicates;

public sealed class Batch6RemainingRulesScannerTests
{
    private static IReadOnlyList<ControlFlowRiskFinding> Scan(string sql)
    {
        var result = SqlScriptParser.ParseText("test.sql", sql);
        Assert.False(result.HasErrors, string.Join("; ", result.Errors.Select(e => e.Message)));
        var catalog = CatalogBuilder.Build([result]);
        return ControlFlowRiskScanner.Scan(result, catalog);
    }

    [Theory]
    [InlineData("SELECT EOMONTH('2026-03-15', NULL);", ControlFlowRiskFindingKind.EomonthNullMonthAsZero, true)]
    [InlineData("SELECT EOMONTH('2026-03-15', 1);", ControlFlowRiskFindingKind.EomonthNullMonthAsZero, false)]
    [InlineData("SELECT CAST('abc' AS VARCHAR(10)) COLLATE Polish_CI_AS;", ControlFlowRiskFindingKind.CollateCodePageCorruption, true)]
    [InlineData("SELECT CAST(N'abc' AS NVARCHAR(10)) COLLATE Polish_CI_AS;", ControlFlowRiskFindingKind.CollateCodePageCorruption, false)]
    [InlineData("SELECT 'abc\\\ndef';", ControlFlowRiskFindingKind.StringLiteralBackslashNewlineContinuation, true)]
    [InlineData("SELECT 'abcdef';", ControlFlowRiskFindingKind.StringLiteralBackslashNewlineContinuation, false)]
    [InlineData("SELECT $1.23456;", ControlFlowRiskFindingKind.MoneyLiteralRounding, true)]
    [InlineData("SELECT $1.2345;", ControlFlowRiskFindingKind.MoneyLiteralRounding, false)]
    [InlineData("DECLARE @d DATETIME = GETDATE(); SELECT 1 WHERE @d LIKE '2026%';", ControlFlowRiskFindingKind.LikeOnNonStringStyleZero, true)]
    [InlineData("DECLARE @s VARCHAR(20) = '2026'; SELECT 1 WHERE @s LIKE '2026%';", ControlFlowRiskFindingKind.LikeOnNonStringStyleZero, false)]
    [InlineData("SELECT NEXT VALUE FOR dbo.Seq1, NEXT VALUE FOR dbo.Seq1;", ControlFlowRiskFindingKind.RepeatedNextValueForSameSequence, true)]
    [InlineData("SELECT NEXT VALUE FOR dbo.Seq1, NEXT VALUE FOR dbo.Seq2;", ControlFlowRiskFindingKind.RepeatedNextValueForSameSequence, false)]
    [InlineData("RAISERROR('Warn', 10, 1); IF @@ERROR <> 0 SELECT 1;", ControlFlowRiskFindingKind.RaiserrorLowSeverityLeavesErrorZero, true)]
    [InlineData("RAISERROR('Warn', 10, 1) WITH SETERROR; IF @@ERROR <> 0 SELECT 1;", ControlFlowRiskFindingKind.RaiserrorLowSeverityLeavesErrorZero, false)]
    [InlineData("SELECT LEFT('abcdef', 2.9);", ControlFlowRiskFindingKind.BuiltinIntArgTruncated, true)]
    [InlineData("SELECT RIGHT('abcdef', 2.9);", ControlFlowRiskFindingKind.BuiltinIntArgTruncated, true)]
    [InlineData("SELECT SUBSTRING('abcdef', 1.9, 2);", ControlFlowRiskFindingKind.BuiltinIntArgTruncated, true)]
    [InlineData("SELECT LEFT('abcdef', 2);", ControlFlowRiskFindingKind.BuiltinIntArgTruncated, false)]
    [InlineData("SELECT COUNT(DISTINCT a), COUNT(DISTINCT b) FROM dbo.T;", ControlFlowRiskFindingKind.MultipleDistinctAggregatesReread, true)]
    [InlineData("SELECT COUNT(DISTINCT a), SUM(b) FROM dbo.T;", ControlFlowRiskFindingKind.MultipleDistinctAggregatesReread, false)]
    [InlineData("SELECT (SELECT MAX(x) FROM dbo.T), (SELECT MAX(x) FROM dbo.T) + 1;", ControlFlowRiskFindingKind.RepeatedScalarSubqueryOrExists, true)]
    [InlineData("SELECT (SELECT MAX(x) FROM dbo.T), (SELECT MIN(x) FROM dbo.T);", ControlFlowRiskFindingKind.RepeatedScalarSubqueryOrExists, false)]
    public void Batch6Rules_FireWhenConditionHolds(string sql, ControlFlowRiskFindingKind expected, bool fires) =>
        Assert.Equal(fires, Scan(sql).Any(f => f.Kind == expected));

    [Fact]
    public void Rls_Ddm_And_UniqueKeyUpdate_FireWhenCatalogConditionsHold()
    {
        const string rlsBlockSql = """
            CREATE TABLE dbo.SecT (Id INT NOT NULL PRIMARY KEY, TenantId INT NOT NULL);
            GO
            CREATE TRIGGER dbo.TR_SecT_IO ON dbo.SecT INSTEAD OF INSERT AS BEGIN SELECT 1; END;
            GO
            CREATE SECURITY POLICY dbo.PolSecT ADD BLOCK PREDICATE dbo.fn_Tenant(TenantId) ON dbo.SecT;
            INSERT INTO dbo.SecT (Id, TenantId) VALUES (1, 2);
            """;
        Assert.Contains(Scan(rlsBlockSql), f => f.Kind == ControlFlowRiskFindingKind.RlsBlockPredicateBypassedByInsteadOfTrigger);

        const string rlsFilterSql = """
            CREATE TABLE dbo.FilT (Id INT NOT NULL PRIMARY KEY, TenantId INT NOT NULL);
            GO
            CREATE SECURITY POLICY dbo.PolFilT ADD FILTER PREDICATE dbo.fn_Tenant(TenantId) ON dbo.FilT;
            UPDATE dbo.FilT SET TenantId = 2 WHERE Id = 1;
            """;
        Assert.Contains(Scan(rlsFilterSql), f => f.Kind == ControlFlowRiskFindingKind.RlsFilterPredicateSilentDmlNoop);

        const string ddmSql = """
            CREATE TABLE dbo.Cust (Id INT NOT NULL PRIMARY KEY, Email VARCHAR(100) MASKED WITH (FUNCTION = 'email()') NULL);
            CREATE TABLE dbo.CopyCust (Email VARCHAR(100) NULL);
            GO
            INSERT INTO dbo.CopyCust (Email) SELECT Email FROM dbo.Cust;
            """;
        Assert.Contains(Scan(ddmSql), f => f.Kind == ControlFlowRiskFindingKind.DdmPersistedByInsertOrSelectInto);

        const string ukUpdateSql = """
            CREATE TABLE dbo.Items (SortKey INT NOT NULL PRIMARY KEY, Payload INT NOT NULL);
            GO
            UPDATE dbo.Items SET SortKey = SortKey + 1;
            """;
        Assert.Contains(Scan(ukUpdateSql), f => f.Kind == ControlFlowRiskFindingKind.UniqueKeyUpdateWideSpool);
    }
}
