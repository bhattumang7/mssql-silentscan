using SilentScan.Core.Predicates;
using SilentScan.Tests.Support;

namespace SilentScan.Tests.Predicates;

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.WriteLossTemporalScaleNarrowingRuleId)]
public sealed class DateTimeToDateTime2ScaleOracleTests : OracleTestFixture
{
    protected override string Ddl => "CREATE TABLE dbo.Holder (Id INT NOT NULL);";

    [Theory]
    [InlineData(2, true)]
    [InlineData(3, true)]
    [InlineData(6, true)]
    [InlineData(7, false)]
    public async Task DateTimeIntoDateTime2_IsReportedOnlyWhenTheGridValueChanges(int scale, bool lost)
    {
        var roundTrips = await ScalarAsync<int>($"DECLARE @s DATETIME = '2024-01-01T00:00:00.003'; DECLARE @t DATETIME2({scale}) = @s; SELECT CASE WHEN CAST(@t AS DATETIME2(7)) = CAST(@s AS DATETIME2(7)) THEN 1 ELSE 0 END;");
        Assert.Equal(!lost, roundTrips == 1);

        var report = await EngineAuthoritativeScan.ScanOnAsync(
            $"CREATE PROCEDURE dbo.P @s DATETIME AS BEGIN DECLARE @t DATETIME2({scale}) = @s; SELECT @t; END\nGO\n", Options, null);

        Assert.Equal(lost, report.FindingsByRuleId.Values.SelectMany(g => g).OfType<WriteLossFinding>()
            .Any(f => f.Kind == WriteLossKind.TemporalScaleNarrowing));
    }
}
