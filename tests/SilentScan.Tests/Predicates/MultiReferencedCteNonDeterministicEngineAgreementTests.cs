using SilentScan.Core.Predicates;
using SilentScan.Core.Reporting.Sarif;
using SilentScan.Tests.Support;
using SilentScan.Verify;

namespace SilentScan.Tests.Predicates;

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.MultiReferencedCteRuleId)]
public abstract class MultiReferencedCteNonDeterministicEngineAgreementTests : OracleTestFixture
{
    private sealed record CteCase(string Name, string Query, int Matches, bool Warns);

    private static readonly CteCase[] Cases =
    [
        new("NewIdWithoutRows", "WITH c AS (SELECT NEWID() AS g) SELECT COUNT(*) FROM c AS a JOIN c AS b ON a.g = b.g;", 0, true),
        new("NewIdOverRows", "WITH c AS (SELECT Id, NEWID() AS g FROM dbo.T) SELECT COUNT(*) FROM c AS a JOIN c AS b ON a.g = b.g;", 0, true),
        new("RandOverRows", "WITH c AS (SELECT Id, RAND() AS r FROM dbo.T) SELECT COUNT(*) FROM c AS a JOIN c AS b ON a.r = b.r;", 0, true),
        new("CryptGenRandomOverRows", "WITH c AS (SELECT Id, CRYPT_GEN_RANDOM(4) AS r FROM dbo.T) SELECT COUNT(*) FROM c AS a JOIN c AS b ON a.r = b.r;", 0, true),
        new("RandomColumnNotRead", "WITH c AS (SELECT Id, NEWID() AS g FROM dbo.T) SELECT COUNT(*) FROM c AS a JOIN c AS b ON a.Id = b.Id;", 3, false),
        new("DeterministicBody", "WITH c AS (SELECT Id, Id * 2 AS d FROM dbo.T) SELECT COUNT(*) FROM c AS a JOIN c AS b ON a.d = b.d;", 3, false),
        new("RandomColumnReadOnce", "WITH c AS (SELECT Id, NEWID() AS g FROM dbo.T) SELECT COUNT(a.g) FROM c AS a JOIN c AS b ON a.Id = b.Id;", 3, false),
    ];

    private const string Marker = "different value";

    public static TheoryData<string> CaseNames() => [.. Cases.Select(c => c.Name)];

    protected override string Ddl => FullDdl;

    private static string FullDdl =>
        "CREATE TABLE dbo.T (Id INT NOT NULL);\nGO\nINSERT INTO dbo.T (Id) VALUES (1), (2), (3);\nGO\n"
        + string.Concat(Cases.Select(c => $"CREATE PROCEDURE dbo.P_{c.Name} AS BEGIN {c.Query} END\nGO\n"));

    [Theory]
    [MemberData(nameof(CaseNames))]
    public async Task ScannerWarnsOfDifferentValuesExactlyWhereTheEngineEvaluatesTheRandomColumnAgainPerReference(string name)
    {
        var match = Cases.Single(c => c.Name == name);

        var matches = await ScalarAsync<int>(match.Query);
        var report = await EngineAuthoritativeScan.ScanOnAsync(FullDdl, Options, null);
        var finding = report.FindingsByRuleId.Values.SelectMany(findings => findings).OfType<MultiReferencedCteFinding>()
            .SingleOrDefault(f => f.SourcePath == $"dbo.P_{name}");
        var warned = finding is not null && SarifReportWriter.Write(report).Contains(Marker, StringComparison.Ordinal) && finding.NonDeterministicColumn is not null;

        Assert.Equal(match.Matches, matches);
        Assert.Equal(match.Warns, warned);
    }
}

public sealed class MultiReferencedCteNonDeterministicOnDockerTests : MultiReferencedCteNonDeterministicEngineAgreementTests
{
}

public sealed class MultiReferencedCteNonDeterministicOnLatestTests : MultiReferencedCteNonDeterministicEngineAgreementTests
{
    protected override SqlServerOptions Options => SqlServerOptions.LocalDockerLatest;
}
