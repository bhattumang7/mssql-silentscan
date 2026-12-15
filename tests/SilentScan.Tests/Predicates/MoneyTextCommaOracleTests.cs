using SilentScan.Core.Predicates;
using SilentScan.Tests.Support;

namespace SilentScan.Tests.Predicates;

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.WriteLossMoneyTextCommaRuleId)]
public sealed class MoneyTextCommaOracleTests : OracleTestFixture
{
    protected override string Ddl => "CREATE TABLE dbo.Holder (Amount MONEY NOT NULL);";

    [Theory]
    [InlineData("1,5", "1.5", true)]
    [InlineData("12,5", "12.5", true)]
    [InlineData("1,234.50", "1234.50", false)]
    [InlineData("1,234,567", "1234567", false)]
    [InlineData("1.5", "1.5", false)]
    [InlineData("1,23", "1.23", true)]
    public async Task CommaInMoneyText_IsReportedExactlyWhenTheStoredValueIsNotTheIntendedOne(string literal, string intended, bool reported)
    {
        await ExecuteAsync($"DELETE dbo.Holder; INSERT dbo.Holder (Amount) VALUES ('{literal}');");
        var stored = await ScalarAsync<decimal>("SELECT CAST(Amount AS DECIMAL(19,4)) FROM dbo.Holder;");
        Assert.Equal(reported, stored != decimal.Parse(intended, System.Globalization.CultureInfo.InvariantCulture));

        var report = await EngineAuthoritativeScan.ScanOnAsync(
            Ddl + $"\nGO\nCREATE PROCEDURE dbo.P AS BEGIN INSERT dbo.Holder (Amount) VALUES ('{literal}'); END\nGO\n", Options, null);

        Assert.Equal(reported, report.FindingsByRuleId.Values.SelectMany(group => group)
            .OfType<WriteLossFinding>()
            .Any(finding => finding.Kind == WriteLossKind.MoneyTextCommaIgnored));
    }
}
