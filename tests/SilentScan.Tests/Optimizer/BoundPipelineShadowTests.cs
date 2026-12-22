using SilentScan.Core.Catalog;
using SilentScan.Core.Parsing;
using SilentScan.Core.Predicates;
using SilentScan.Core.Reporting;
using Xunit.Abstractions;

namespace SilentScan.Tests.Optimizer;

public sealed class BoundPipelineShadowTests(ITestOutputHelper output)
{
    [Fact]
    public void TheShadowLeavesFindingsOfTheFixturesUnchanged()
    {
        var root = Path.Combine(AppContext.BaseDirectory, "fixtures");
        var shadow = new BoundPipelineShadow();
        foreach (var path in Directory.EnumerateFiles(root, "*.sql", SearchOption.AllDirectories).Order(StringComparer.Ordinal))
        {
            var parsed = new[] { SqlScriptParser.ParseFile(path) };
            var off = ScanReportBuilder.BuildFromParseResults(parsed, CatalogBuilder.Build(parsed), null, null, null, applyCatalogPasses: true);
            var on = ScanReportBuilder.BuildFromParseResults(parsed, CatalogBuilder.Build(parsed), null, null, null, applyCatalogPasses: true, shadow);
            Assert.Equal(System.Text.Json.JsonSerializer.Serialize(off), System.Text.Json.JsonSerializer.Serialize(on));
        }

        Assert.NotEmpty(shadow.Records);
        foreach (var group in shadow.Records.GroupBy(record => (record.Outcome, record.Detail)).OrderByDescending(group => group.Count()))
        {
            output.WriteLine($"{group.Count()} {group.Key.Outcome} {group.Key.Detail} e.g. {Path.GetRelativePath(root, group.First().SourcePath)}:{group.First().Line}");
        }
    }
}
