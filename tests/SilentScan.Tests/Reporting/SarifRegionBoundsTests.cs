using System.Text.Json;
using SilentScan.Core.Reporting.Sarif;
using SilentScan.Tests.Support;

namespace SilentScan.Tests.Reporting;

[Trait("Category", "Oracle")]
public sealed class SarifRegionBoundsTests
{
    [Fact]
    public async Task CatalogFindings_NeverCarryAStartLineOrColumnBelowOne()
    {
        var report = await EngineAuthoritativeScan.ScanAsync(
            "CREATE TABLE dbo.Heap (Id INT NOT NULL, Grp INT NOT NULL);\nGO\nCREATE INDEX IxGrp ON dbo.Heap (Grp);\nGO\n");

        using var document = JsonDocument.Parse(SarifReportWriter.Write(report));
        var regions = document.RootElement.GetProperty("runs")[0].GetProperty("results").EnumerateArray()
            .Select(result => result.GetProperty("locations")[0].GetProperty("physicalLocation").GetProperty("region"))
            .ToList();

        Assert.NotEmpty(regions);
        Assert.All(regions, region =>
        {
            Assert.True(region.GetProperty("startLine").GetInt32() >= 1);
            Assert.True(!region.TryGetProperty("startColumn", out var column) || column.GetInt32() >= 1);
        });
    }
}
