using SilentScan.Core.Predicates;
using SilentScan.Tests.Support;

namespace SilentScan.Tests.Predicates;

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.WriteLossLengthTruncationRuleId)]
public sealed class NegativeIntegerIntoTextOracleTests : OracleTestFixture
{
    protected override string Ddl => "CREATE TABLE dbo.Holder (Id INT NOT NULL);";

    [Theory]
    [InlineData("-12345", 5, true)]
    [InlineData("-1234", 5, false)]
    [InlineData("12345", 5, false)]
    [InlineData("2147483647", 10, false)]
    public async Task IntegerLiteralIntoShortVarchar_IsReportedWhenTheSignedTextDoesNotFit(string literal, int length, bool lost)
    {
        var stored = await ScalarAsync<string>($"DECLARE @v VARCHAR({length}) = {literal}; SELECT @v;");
        Assert.Equal(lost, stored == "*");

        var report = await EngineAuthoritativeScan.ScanOnAsync(
            $"CREATE PROCEDURE dbo.P AS BEGIN DECLARE @v VARCHAR({length}) = {literal}; SELECT @v; END\nGO\n", Options, null);

        Assert.Equal(lost, report.FindingsByRuleId.Values.SelectMany(group => group)
            .OfType<WriteLossFinding>()
            .Any(finding => finding.Kind == WriteLossKind.LengthTruncation));
    }
}
