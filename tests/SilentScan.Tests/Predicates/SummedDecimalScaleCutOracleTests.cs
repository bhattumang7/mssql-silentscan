using SilentScan.Core.Predicates;
using SilentScan.Tests.Support;

namespace SilentScan.Tests.Predicates;

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.WriteLossDecimalScaleRuleId)]
public sealed class SummedDecimalScaleCutOracleTests : OracleTestFixture
{
    protected override string Ddl => """
        CREATE TABLE dbo.Rates (Fine DECIMAL(18,8) NOT NULL, Coarse DECIMAL(9,2) NOT NULL);
        INSERT INTO dbo.Rates VALUES (0.12345678, 1.00);
        """;

    [Theory]
    [InlineData("SUM(Fine) * SUM(Coarse)", true)]
    [InlineData("SUM(Coarse) * SUM(Coarse)", false)]
    public async Task ProductOfSums_IsReportedWhenTheResultScaleDropsBelowAnOperand(string expression, bool cut)
    {
        var scale = await ScalarAsync<int>(
            $"SELECT CAST(SQL_VARIANT_PROPERTY({expression}, 'Scale') AS INT) FROM dbo.Rates;");
        Assert.Equal(cut, scale < 8 && expression.Contains("Fine", StringComparison.Ordinal));

        var report = await EngineAuthoritativeScan.ScanOnAsync(
            Ddl + $"\nGO\nCREATE PROCEDURE dbo.P AS BEGIN SELECT {expression} AS V FROM dbo.Rates; END\nGO\n", Options, null);

        Assert.Equal(cut, report.FindingsByRuleId.Values.SelectMany(group => group)
            .OfType<WriteLossFinding>()
            .Any(finding => finding.Kind == WriteLossKind.DecimalScaleCut));
    }

    [Fact]
    public async Task ProductOfEqualScaleHighPrecisionDecimals_ReportsDecimalScaleCutWhenProductScaleIsTruncated()
    {
        var sql = """
            CREATE TABLE dbo.HighScale (A DECIMAL(38,6) NOT NULL, B DECIMAL(38,6) NOT NULL);
            INSERT INTO dbo.HighScale VALUES (0.000100, 0.000100);
            """;
        var productScale = await ScalarAsync<int>(
            sql + "\nSELECT CAST(SQL_VARIANT_PROPERTY(A * B, 'Scale') AS INT) FROM dbo.HighScale;");
        Assert.Equal(6, productScale);

        var report = await EngineAuthoritativeScan.ScanOnAsync(
            sql + "\nGO\nCREATE PROCEDURE dbo.P2 AS BEGIN SELECT A * B AS V FROM dbo.HighScale; END\nGO\n", Options, null);

        Assert.Contains(report.FindingsByRuleId.Values.SelectMany(group => group).OfType<WriteLossFinding>(),
            finding => finding.Kind == WriteLossKind.DecimalScaleCut);
    }

    [Fact]
    public async Task DivisionOfHighPrecisionDecimals_ReportsDecimalScaleCutWhenDivisionScaleIsTruncated()
    {
        var sql = """
            CREATE TABLE dbo.HighDiv (A DECIMAL(38,2) NOT NULL, B DECIMAL(38,2) NOT NULL);
            INSERT INTO dbo.HighDiv VALUES (1.00, 3.00);
            """;
        var divScale = await ScalarAsync<int>(
            sql + "\nSELECT CAST(SQL_VARIANT_PROPERTY(A / B, 'Scale') AS INT) FROM dbo.HighDiv;");
        Assert.Equal(6, divScale);

        var report = await EngineAuthoritativeScan.ScanOnAsync(
            sql + "\nGO\nCREATE PROCEDURE dbo.P3 AS BEGIN SELECT A / B AS V FROM dbo.HighDiv; END\nGO\n", Options, null);

        Assert.Contains(report.FindingsByRuleId.Values.SelectMany(group => group).OfType<WriteLossFinding>(),
            finding => finding.Kind == WriteLossKind.DecimalScaleCut);
    }
}
