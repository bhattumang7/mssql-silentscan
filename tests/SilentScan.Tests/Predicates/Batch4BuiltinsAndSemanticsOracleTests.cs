using SilentScan.Core.Catalog;
using SilentScan.Core.Parsing;
using SilentScan.Core.Predicates;
using SilentScan.Core.Rules;
using SilentScan.Tests.Support;

namespace SilentScan.Tests.Predicates;

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.ControlFlowRiskUnpivotDropsNullRowsRuleId)]
[Trait("Rule", FindingRuleIds.ControlFlowRiskForXmlMissingTypeRuleId)]
[Trait("Rule", FindingRuleIds.ControlFlowRiskProductDecimalScaleNarrowedRuleId)]
[Trait("Rule", FindingRuleIds.ControlFlowRiskVectorPropertyUnknownNameRuleId)]
[Trait("Rule", FindingRuleIds.ControlFlowRiskGenerateSeriesEmptyRangeRuleId)]
[Trait("Rule", FindingRuleIds.ControlFlowRiskDateBucketUtcOrNullOriginRuleId)]
[Trait("Rule", FindingRuleIds.ControlFlowRiskDifferenceUsesLegacySoundexRuleId)]
[Trait("Rule", FindingRuleIds.ControlFlowRiskDateTimeFromPartsMsRoundingRuleId)]
[Trait("Rule", FindingRuleIds.ControlFlowRiskFloatLiteralUnderflowRuleId)]
[Trait("Rule", FindingRuleIds.ControlFlowRiskTryParseAndFormatPitfallsRuleId)]
[Trait("Rule", FindingRuleIds.ControlFlowRiskSpatialPrecisionAndNoOpRuleId)]
public sealed class Batch4BuiltinsAndSemanticsOracleTests : OracleTestFixture
{
    protected override SilentScan.Verify.SqlServerOptions Options => SilentScan.Verify.SqlServerOptions.LocalDockerLatest;

    protected override async Task SeedAsync() =>
        await ExecuteAsync("ALTER DATABASE SCOPED CONFIGURATION SET PREVIEW_FEATURES = ON;");

    protected override string Ddl => """
        CREATE TABLE dbo.UnpivotSrc (Id INT NOT NULL PRIMARY KEY, A INT NULL, B INT NULL);
        INSERT INTO dbo.UnpivotSrc VALUES (1, NULL, NULL);
        """;

    [Fact]
    public async Task Unpivot_DropsAllNullRow_AndScannerFlagsIt()
    {
        const string sql = "SELECT COUNT(*) FROM dbo.UnpivotSrc UNPIVOT (V FOR K IN (A, B)) u;";
        Assert.Equal(0, await ScalarAsync<int>(sql));
        var parsed = SqlScriptParser.ParseText("probe.sql", $"{Ddl}\nGO\n{sql}");
        var catalog = CatalogBuilder.Build([parsed]);
        Assert.Single(ControlFlowRiskScanner.Scan(parsed, catalog), f => f.Kind == ControlFlowRiskFindingKind.UnpivotDropsNullRows);
    }

    [Fact]
    public async Task VectorProperty_UnknownPropertyReturnsNull_AndGenerateSeriesTinyIntDescReturnsZeroRows()
    {
        const string vpSql = "SELECT VECTORPROPERTY(CAST('[1,2]' AS VECTOR(2)), 'Dimension');";
        Assert.Null(await ScalarAsync<int?>(vpSql));

        const string gsSql = "SELECT COUNT(*) FROM GENERATE_SERIES(CAST(10 AS TINYINT), CAST(1 AS TINYINT));";
        Assert.Equal(0, await ScalarAsync<int>(gsSql));
    }

    [Fact]
    public async Task FloatUnderflow_TryParseGroupedFloat_AndGeodeticBufferNoOp_MatchSql2025()
    {
        Assert.Equal(0d, await ScalarAsync<double>("SELECT 1e-315;"));
        Assert.Null(await ScalarAsync<double?>("SELECT TRY_PARSE('1,234.56' AS FLOAT USING 'en-US');"));
        Assert.Equal("Point", await ScalarAsync<string>("SELECT geography::Point(0, 0, 4326).STBuffer(0.005).STGeometryType();"));
    }
}
