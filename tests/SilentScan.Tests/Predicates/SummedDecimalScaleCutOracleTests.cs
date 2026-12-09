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
}
