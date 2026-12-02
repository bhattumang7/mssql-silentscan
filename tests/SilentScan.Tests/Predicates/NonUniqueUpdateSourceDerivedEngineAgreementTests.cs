using SilentScan.Core.Predicates;
using SilentScan.Tests.Support;
using SilentScan.Verify;

namespace SilentScan.Tests.Predicates;

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.NonUniqueUpdateSourceRuleId)]
public abstract class NonUniqueUpdateSourceDerivedEngineAgreementTests : OracleTestFixture
{
    private sealed record UpdateCase(string Name, string Statement, int[] PossibleResults)
    {
        public bool Ambiguous => PossibleResults.Length > 1;
    }

    private static readonly UpdateCase[] Cases =
    [
        new("DerivedPlain", "UPDATE t SET t.Val = s.V FROM dbo.Tgt AS t JOIN (SELECT K, V FROM dbo.SrcMany) AS s ON t.Id = s.K;", [100, 200]),
        new("DerivedRenamedColumns", "UPDATE t SET t.Val = s.V2 FROM dbo.Tgt AS t JOIN (SELECT K AS K2, V AS V2 FROM dbo.SrcMany) AS s ON t.Id = s.K2;", [100, 200]),
        new("DerivedFirstInJoin", "UPDATE t SET t.Val = s.V FROM (SELECT K, V FROM dbo.SrcMany) AS s JOIN dbo.Tgt AS t ON t.Id = s.K;", [100, 200]),
        new("DerivedFiltered", "UPDATE t SET t.Val = s.V FROM dbo.Tgt AS t JOIN (SELECT K, V FROM dbo.SrcMany WHERE V > 0) AS s ON t.Id = s.K;", [100, 200]),
        new("CteJoin", "WITH s AS (SELECT K, V FROM dbo.SrcMany) UPDATE t SET t.Val = s.V FROM dbo.Tgt AS t JOIN s ON t.Id = s.K;", [100, 200]),
        new("DerivedCompositeNotPinned", "UPDATE t SET t.Val = s.V FROM dbo.Tgt AS t JOIN (SELECT K, V FROM dbo.SrcComp) AS s ON t.Id = s.K;", [111, 222]),
        new("DerivedUnique", "UPDATE t SET t.Val = s.V FROM dbo.Tgt AS t JOIN (SELECT K, V FROM dbo.SrcOne) AS s ON t.Id = s.K;", [10]),
        new("DerivedGrouped", "UPDATE t SET t.Val = s.V FROM dbo.Tgt AS t JOIN (SELECT K, MAX(V) AS V FROM dbo.SrcMany GROUP BY K) AS s ON t.Id = s.K;", [200]),
        new("DerivedTop", "UPDATE t SET t.Val = s.V FROM dbo.Tgt AS t JOIN (SELECT TOP (1) K, V FROM dbo.SrcMany ORDER BY V) AS s ON t.Id = s.K;", [100]),
        new("DerivedCompositePinned", "UPDATE t SET t.Val = s.V FROM dbo.Tgt AS t JOIN (SELECT K, V FROM dbo.SrcComp WHERE C = 10) AS s ON t.Id = s.K;", [111]),
        new("DerivedSetReadsOnlyTheKey", "UPDATE t SET t.Val = s.K FROM dbo.Tgt AS t JOIN (SELECT K, V FROM dbo.SrcMany) AS s ON t.Id = s.K;", [1]),
        new("CteUnique", "WITH s AS (SELECT K, V FROM dbo.SrcOne) UPDATE t SET t.Val = s.V FROM dbo.Tgt AS t JOIN s ON t.Id = s.K;", [10]),
    ];

    public static TheoryData<string> CaseNames() => [.. Cases.Select(c => c.Name)];

    protected override string Ddl => FullDdl;

    private static string FullDdl =>
        "CREATE TABLE dbo.Tgt (Id INT NOT NULL PRIMARY KEY, Val INT NULL);\nGO\n"
        + "CREATE TABLE dbo.SrcMany (K INT NOT NULL, V INT NOT NULL);\nGO\n"
        + "CREATE TABLE dbo.SrcOne (K INT NOT NULL, V INT NOT NULL);\nGO\n"
        + "CREATE UNIQUE INDEX UX_SrcOne ON dbo.SrcOne (K);\nGO\n"
        + "CREATE TABLE dbo.SrcComp (K INT NOT NULL, C INT NOT NULL, V INT NOT NULL, CONSTRAINT UX_SrcComp UNIQUE (K, C));\nGO\n"
        + string.Concat(Cases.Select(c => $"CREATE PROCEDURE dbo.P_{c.Name} AS BEGIN {c.Statement} END\nGO\n"));

    private async Task<HashSet<string>> FlaggedProceduresAsync()
    {
        var report = await EngineAuthoritativeScan.ScanOnAsync(FullDdl, Options, null);
        return [.. report.FindingsByRuleId.Values.SelectMany(findings => findings).OfType<NonUniqueUpdateSourceFinding>().Select(f => f.SourcePath)];
    }

    [Theory]
    [MemberData(nameof(CaseNames))]
    public async Task ScannerFlagsTheUpdateExactlyWhereSeveralSourceRowsMatchAndTheEngineKeepsOne(string name)
    {
        var match = Cases.Single(c => c.Name == name);
        await ExecuteAsync(
            "DELETE FROM dbo.Tgt; DELETE FROM dbo.SrcMany; DELETE FROM dbo.SrcOne; DELETE FROM dbo.SrcComp;"
            + "INSERT INTO dbo.Tgt (Id, Val) VALUES (1, NULL);"
            + "INSERT INTO dbo.SrcMany (K, V) VALUES (1, 100), (1, 200);"
            + "INSERT INTO dbo.SrcOne (K, V) VALUES (1, 10);"
            + "INSERT INTO dbo.SrcComp (K, C, V) VALUES (1, 10, 111), (1, 20, 222);");

        await ExecuteAsync(match.Statement);
        var result = await ScalarAsync<int>("SELECT Val FROM dbo.Tgt WHERE Id = 1;");
        var flagged = (await FlaggedProceduresAsync()).Contains($"dbo.P_{name}");

        Assert.Contains(result, match.PossibleResults);
        Assert.Equal(match.Ambiguous, flagged);
    }
}

public sealed class NonUniqueUpdateSourceDerivedOnDockerTests : NonUniqueUpdateSourceDerivedEngineAgreementTests
{
}

public sealed class NonUniqueUpdateSourceDerivedOnLatestTests : NonUniqueUpdateSourceDerivedEngineAgreementTests
{
    protected override SqlServerOptions Options => SqlServerOptions.LocalDockerLatest;
}
