using SilentScan.Core.Predicates;
using SilentScan.Tests.Support;

namespace SilentScan.Tests.Predicates;

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.WriteLossLengthTruncationRuleId)]
public sealed class LongTextToGuidOracleTests : OracleTestFixture
{
    private const string Guid36 = "0E984725-C51C-4BF4-9960-E1C80E27ABA0";

    protected override string Ddl => "CREATE TABLE dbo.Holder (Id UNIQUEIDENTIFIER NOT NULL);";

    [Theory]
    [InlineData(Guid36 + "wrong", true)]
    [InlineData(Guid36, false)]
    [InlineData("{" + Guid36 + "}wrong", true)]
    [InlineData("{" + Guid36 + "}", false)]
    [InlineData("{" + Guid36 + "}   ", false)]
    public async Task LongLiteralStoredAsGuid_IsReportedAsCut(string literal, bool cut)
    {
        await ExecuteAsync($"DELETE dbo.Holder; INSERT dbo.Holder (Id) VALUES ('{literal}');");
        Assert.Equal(Guid36, await ScalarAsync<string>("SELECT CONVERT(VARCHAR(36), Id) FROM dbo.Holder;"));

        var report = await EngineAuthoritativeScan.ScanOnAsync(
            Ddl + $"\nGO\nCREATE PROCEDURE dbo.P AS BEGIN INSERT dbo.Holder (Id) VALUES ('{literal}'); END\nGO\n", Options, null);

        Assert.Equal(cut, report.FindingsByRuleId.Values.SelectMany(group => group)
            .OfType<WriteLossFinding>()
            .Any(finding => finding.Kind == WriteLossKind.LengthTruncation));
    }
}
