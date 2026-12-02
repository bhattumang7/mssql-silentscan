using SilentScan.Core.Catalog;
using SilentScan.Core.Common;
using SilentScan.Core.Diagnostics;
using SilentScan.Core.Lineage;
using SilentScan.Core.Parsing;
using SilentScan.Core.Predicates;
using SilentScan.Tests.Support;

namespace SilentScan.Tests.Predicates;

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.WriteLossNumericScaleNarrowingRuleId)]
[Trait("Rule", FindingRuleIds.WriteLossLengthTruncationRuleId)]
[Trait("Rule", FindingRuleIds.WriteLossTemporalPrecisionLossRuleId)]
public sealed class MergeInsertWriteLossEngineAgreementTests : OracleTestFixture
{
    protected override string Ddl => "CREATE TABLE dbo.Unused (Id INT NULL);";

    [Theory]
    [InlineData("DECIMAL(10,5)", "DECIMAL(10,2)", "1.23456", true)]
    [InlineData("DECIMAL(10,2)", "DECIMAL(10,2)", "1.23", false)]
    [InlineData("DECIMAL(10,2)", "DECIMAL(12,4)", "1.23", false)]
    [InlineData("NVARCHAR(10)", "VARCHAR(10)", "N'abc' + NCHAR(960)", true)]
    [InlineData("VARCHAR(10)", "VARCHAR(10)", "'abc'", false)]
    [InlineData("DATETIME2(7)", "DATETIME2(0)", "'10:00:00.9999999'", true)]
    [InlineData("DATETIME2(0)", "DATETIME2(0)", "'2024-03-15T10:00:00'", false)]
    public async Task MergeWhenNotMatchedInsert_IsReportedExactlyWhereTheEngineChangesTheStoredValue(
        string sourceType, string targetType, string value, bool loses)
    {
        var stored = await ScalarAsync<int>(
            $"""
            DECLARE @source {sourceType} = {value};
            DECLARE @target TABLE (K INT NOT NULL, C {targetType} NULL);
            DECLARE @src TABLE (K INT NOT NULL, V {sourceType} NULL);
            INSERT @src (K, V) VALUES (1, @source);
            MERGE @target AS t USING @src AS s ON t.K = s.K
            WHEN NOT MATCHED THEN INSERT (K, C) VALUES (s.K, s.V);
            SELECT CASE WHEN CONVERT(VARBINARY(64), CONVERT({sourceType}, (SELECT C FROM @target))) = CONVERT(VARBINARY(64), @source) THEN 0 ELSE 1 END;
            """);

        Assert.Equal(loses, stored == 1);

        var script = $"""
            CREATE TABLE dbo.Tgt (K INT NOT NULL, C {targetType} NULL);
            GO
            CREATE TABLE dbo.Src (K INT NOT NULL, V {sourceType} NULL);
            GO
            CREATE PROCEDURE dbo.P AS
            MERGE dbo.Tgt AS t USING dbo.Src AS s ON t.K = s.K
            WHEN NOT MATCHED THEN INSERT (K, C) VALUES (s.K, s.V);
            """;

        Assert.Equal(loses, Extract(script).Count > 0);
    }

    [Theory]
    [InlineData("DECIMAL(10,5)", "DECIMAL(10,2)", "1.23456", true)]
    [InlineData("DECIMAL(10,2)", "DECIMAL(10,2)", "1.23", false)]
    [InlineData("NVARCHAR(10)", "VARCHAR(10)", "N'abc' + NCHAR(960)", true)]
    [InlineData("VARCHAR(10)", "VARCHAR(10)", "'abc'", false)]
    [InlineData("DATETIME2(7)", "DATETIME2(0)", "'10:00:00.9999999'", true)]
    [InlineData("DATETIME2(0)", "DATETIME2(0)", "'2024-03-15T10:00:00'", false)]
    public async Task OutputInto_IsReportedExactlyWhereTheEngineChangesTheStoredValue(string sourceType, string targetType, string value, bool loses)
    {
        var stored = await ScalarAsync<int>(
            $"""
            DECLARE @source {sourceType} = {value};
            DECLARE @src TABLE (V {sourceType} NULL);
            DECLARE @log TABLE (C {targetType} NULL);
            INSERT @src (V) OUTPUT inserted.V INTO @log (C) VALUES (@source);
            SELECT CASE WHEN CONVERT(VARBINARY(64), CONVERT({sourceType}, (SELECT C FROM @log))) = CONVERT(VARBINARY(64), @source) THEN 0 ELSE 1 END;
            """);

        Assert.Equal(loses, stored == 1);

        var script = $"""
            CREATE TABLE dbo.Src (V {sourceType} NULL);
            GO
            CREATE TABLE dbo.Log (C {targetType} NULL);
            GO
            CREATE PROCEDURE dbo.P @v {sourceType} AS
            INSERT dbo.Src (V) OUTPUT inserted.V INTO dbo.Log (C) VALUES (@v);
            """;

        Assert.Equal(loses, Extract(script).Count > 0);
    }

    [Fact]
    public void MergeWhenNotMatchedInsertWithoutColumnList_IsAnalyzedAgainstTheTargetColumnsInOrder()
    {
        var script = """
            CREATE TABLE dbo.Tgt (K INT NOT NULL, C DECIMAL(10,2) NULL);
            GO
            CREATE TABLE dbo.Src (K INT NOT NULL, V DECIMAL(10,5) NULL);
            GO
            CREATE PROCEDURE dbo.P AS
            MERGE dbo.Tgt AS t USING dbo.Src AS s ON t.K = s.K
            WHEN NOT MATCHED THEN INSERT VALUES (s.K, s.V);
            """;

        Assert.Single(Extract(script));
    }

    private static IReadOnlyList<WriteLossFinding> Extract(string script)
    {
        var result = SqlScriptParser.ParseText("test.sql", script);
        Assert.False(result.HasErrors, string.Join("; ", result.Errors.Select(e => e.Message)));
        var catalog = CatalogBuilder.Build([result]);
        var lineage = LineageResolver.Resolve(catalog, [result]);
        var callGraph = ProcCallGraphBuilder.Build([result], catalog, new SkipLedger());
        return TypedPredicateExtractor.Extract(result, catalog, lineage, callGraph: callGraph).WriteLossFindings;
    }
}
