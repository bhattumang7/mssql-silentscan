using SilentScan.Core.Predicates;
using SilentScan.Tests.Support;

namespace SilentScan.Tests.Predicates;

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.Tier1FunctionWrappedColumnRuleId)]
[Trait("Rule", FindingRuleIds.Tier1ColumnArithmeticRuleId)]
[Trait("Rule", FindingRuleIds.Tier1CaseFoldOnColumnRuleId)]
[Trait("Rule", FindingRuleIds.ExpressionDerivedRuleId)]
public sealed class UnindexedWrappedColumnEngineAgreementTests : OracleTestFixture
{
    private sealed record WrapCase(string Name, string Source, string WrappedPredicate, string BarePredicate);

    private static readonly WrapCase[] Cases =
    [
        new("IndexedFunction", "dbo.K", "LTRIM(Ix) = 'a'", "Ix = 'a'"),
        new("UnindexedFunction", "dbo.K", "LTRIM(Un) = 'a'", "Un = 'a'"),
        new("IndexedArithmetic", "dbo.K", "N + 1 = 5", "N = 4"),
        new("UnindexedArithmetic", "dbo.K", "Nu + 1 = 5", "Nu = 4"),
        new("IndexedCaseFold", "dbo.K", "UPPER(Ix) = 'A'", "Ix = 'A'"),
        new("UnindexedCaseFold", "dbo.K", "UPPER(Un) = 'A'", "Un = 'A'"),
        new("IndexedViewColumn", "dbo.VIx", "W = 'a'", "Ix = 'a'"),
        new("UnindexedViewColumn", "dbo.VUn", "W = 'a'", "Un = 'a'"),
    ];

    private static readonly Lazy<Task<HashSet<string>>> FlaggedProcedures = new(FlaggedProceduresAsync);

    public static TheoryData<string> CaseNames() => [.. Cases.Select(c => c.Name)];

    protected override string Ddl => FullDdl;

    private static string FullDdl => SchemaDdl + string.Concat(Cases.Select(ProcedureDdl));

    private static string SchemaDdl => """
        CREATE TABLE dbo.K (
            Id INT NOT NULL PRIMARY KEY, Ix VARCHAR(20) NOT NULL, Un VARCHAR(20) NOT NULL, N INT NOT NULL, Nu INT NOT NULL);
        GO
        CREATE INDEX IX_Ix ON dbo.K (Ix);
        CREATE INDEX IX_N ON dbo.K (N);
        GO
        CREATE VIEW dbo.VIx AS SELECT Id, Ix, LTRIM(Ix) AS W FROM dbo.K;
        GO
        CREATE VIEW dbo.VUn AS SELECT Id, Un, LTRIM(Un) AS W FROM dbo.K;
        GO

        """;

    private static string ProcedureDdl(WrapCase c) =>
        $"CREATE PROCEDURE dbo.{c.Name} AS SELECT Id FROM {c.Source} WITH (FORCESEEK) WHERE {c.WrappedPredicate};\nGO\n"
        + $"CREATE PROCEDURE dbo.{c.Name}Bare AS SELECT Id FROM dbo.K WITH (FORCESEEK) WHERE {c.BarePredicate};\nGO\n";

    private static async Task<HashSet<string>> FlaggedProceduresAsync()
    {
        var report = await EngineAuthoritativeScan.ScanAsync(FullDdl);
        var findings = report.FindingsByRuleId.Values.SelectMany(items => items).ToList();
        return
        [
            .. findings.OfType<SargabilityFinding>().Select(f => f.SourcePath),
            .. findings.OfType<ExpressionDerivedFinding>().Select(f => f.SourcePath),
        ];
    }

    [Theory]
    [MemberData(nameof(CaseNames))]
    public async Task ScannerReportsTheWrapExactlyWhereItCostsTheEngineASeek(string name)
    {
        var wrap = Cases.Single(c => c.Name == name);

        var wrappedError = await SqlErrorNumberAsync($"EXEC dbo.{wrap.Name};");
        var bareError = await SqlErrorNumberAsync($"EXEC dbo.{wrap.Name}Bare;");
        var flagged = (await FlaggedProcedures.Value).Contains($"dbo.{wrap.Name}");

        var seekLost = wrappedError is not null && bareError is null;
        Assert.Equal(seekLost, flagged);
        Assert.Equal(name.StartsWith("Indexed", StringComparison.Ordinal), seekLost);
    }
}
