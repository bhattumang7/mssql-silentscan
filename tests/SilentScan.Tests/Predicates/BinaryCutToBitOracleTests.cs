using SilentScan.Core.Predicates;
using SilentScan.Tests.Support;

namespace SilentScan.Tests.Predicates;

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.WriteLossLengthTruncationRuleId)]
public sealed class BinaryCutToBitOracleTests : OracleTestFixture
{
    protected override string Ddl => "CREATE TABLE dbo.Holder (Id INT NOT NULL);";

    [Theory]
    [InlineData(2, true)]
    [InlineData(1, false)]
    public async Task BinaryAssignedToBit_IsReportedWhenBytesAreCut(int length, bool cut)
    {
        Assert.Equal(cut ? 0 : 1, await ScalarAsync<int>(
            $"DECLARE @v BINARY({length}) = {(cut ? "0x0100" : "0x01")}; DECLARE @b BIT = @v; SELECT CAST(@b AS INT);"));

        var report = await EngineAuthoritativeScan.ScanOnAsync(
            $"CREATE PROCEDURE dbo.P @v BINARY({length}) AS BEGIN DECLARE @b BIT = @v; SELECT @b; END\nGO\n", Options, null);

        Assert.Equal(cut, report.FindingsByRuleId.Values.SelectMany(group => group)
            .OfType<WriteLossFinding>()
            .Any(finding => finding.Kind == WriteLossKind.LengthTruncation));
    }
}
