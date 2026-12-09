using System.Text.Json;
using SilentScan.Core.Reporting;
using SilentScan.Core.Reporting.Sarif;
using SilentScan.Tests.Support;

namespace SilentScan.Tests.Reporting;

public sealed class SarifMeasuredPrecisionTests
{
    private const string UnicodeRule = "silentscan/write-loss/unicode-to-non-unicode";

    [Fact]
    public async Task Write_RuleMeasuredBelowHalfPrecision_IsReportedAsLowConfidenceNote()
    {
        var report = await EngineAuthoritativeScan.ScanAsync(
            "CREATE PROCEDURE dbo.P @p NVARCHAR(40) AS BEGIN DECLARE @v VARCHAR(40); SET @v = @p; SELECT @v; END\nGO\n");

        using var document = JsonDocument.Parse(SarifReportWriter.Write(report));
        var results = document.RootElement.GetProperty("runs")[0].GetProperty("results").EnumerateArray()
            .Where(result => result.GetProperty("ruleId").GetString()!.StartsWith(UnicodeRule, StringComparison.Ordinal))
            .ToList();

        Assert.NotEmpty(results);
        Assert.All(results, result =>
        {
            Assert.Equal(UnicodeRule + "/low-confidence", result.GetProperty("ruleId").GetString());
            Assert.Equal("note", result.GetProperty("level").GetString());
        });
    }

    [Fact]
    public void LowPrecisionRuleIds_AreOnlyRulesWithEnoughDecidedFindingsBelowHalf()
    {
        var capped = RulePrecisionLedger.Entries.Where(entry => RulePrecisionLedger.CapsConfidence(entry.RuleId)).ToList();

        Assert.NotEmpty(capped);
        Assert.All(capped, entry => Assert.True(entry.Decided >= RulePrecisionLedger.MinimumDecided && entry.Precision < RulePrecisionLedger.MinimumPrecision));
        Assert.DoesNotContain(RulePrecisionLedger.Entries.Where(entry => !RulePrecisionLedger.CapsConfidence(entry.RuleId)),
            entry => entry.Decided >= RulePrecisionLedger.MinimumDecided && entry.Precision < RulePrecisionLedger.MinimumPrecision);
    }
}
