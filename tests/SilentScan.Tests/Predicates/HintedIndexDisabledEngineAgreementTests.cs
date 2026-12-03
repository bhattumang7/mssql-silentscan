using SilentScan.Core.Predicates;
using SilentScan.Tests.Support;

namespace SilentScan.Tests.Predicates;

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.IndexHintHintedIndexNotSeekableRuleId)]
public sealed class HintedIndexDisabledEngineAgreementTests : OracleTestFixture
{
    private const int DisabledIndexHinted = 315;

    private sealed record HintCase(string Name, string Index, bool Flagged, int? EngineError);

    private static readonly HintCase[] Cases =
    [
        new("EnabledIndexLeadingTheUnboundColumn", "IX_T_B", true, null),
        new("DisabledIndexLeadingTheUnboundColumn", "IX_T_B_Off", false, DisabledIndexHinted),
    ];

    protected override string Ddl => FullDdl;

    private static string FullDdl =>
        """
        CREATE TABLE dbo.T (Id INT NOT NULL PRIMARY KEY, A INT NOT NULL, B INT NOT NULL);
        GO
        CREATE INDEX IX_T_A ON dbo.T (A);
        CREATE INDEX IX_T_B ON dbo.T (B);
        CREATE INDEX IX_T_B_Off ON dbo.T (B);
        ALTER INDEX IX_T_B_Off ON dbo.T DISABLE;
        GO

        """
        + string.Concat(Cases.Select(c => $"CREATE PROCEDURE dbo.{c.Name} AS SELECT Id FROM dbo.T WITH (INDEX({c.Index})) WHERE A = 5;\nGO\n"));

    public static TheoryData<string> CaseNames() => [.. Cases.Select(c => c.Name)];

    [Theory]
    [MemberData(nameof(CaseNames))]
    public async Task ScannerReportsTheHintExactlyWhereTheEngineCanRunItAndItCannotSeek(string name)
    {
        var hint = Cases.Single(c => c.Name == name);

        var engineError = await SqlErrorNumberAsync($"EXEC dbo.{name};");
        var report = await EngineAuthoritativeScan.ScanAsync(FullDdl);
        var flagged = report.FindingsByRuleId.Values.SelectMany(findings => findings).OfType<IndexHintFinding>().Any(f => f.SourcePath == $"dbo.{name}");

        Assert.Equal(hint.EngineError, engineError);
        Assert.Equal(hint.Flagged, flagged);
    }
}
