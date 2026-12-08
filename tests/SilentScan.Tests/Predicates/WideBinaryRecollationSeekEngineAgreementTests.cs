using SilentScan.Core.Predicates;
using SilentScan.Core.Rules;
using SilentScan.Tests.Support;
using SilentScan.Verify;

namespace SilentScan.Tests.Predicates;

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.VerdictScanForcedRuleId)]
public abstract class WideBinaryRecollationSeekEngineAgreementTests : OracleTestFixture
{
    private const int NoPlanBecauseOfHints = 8622;

    private sealed record Case(string Name, string ColumnCollation, string OperandCollation, bool Seeks);

    private static readonly Case[] Cases =
    [
        new("Latin1Bin2ToOtherBin2", "Latin1_General_BIN2", "Japanese_Unicode_BIN2", true),
        new("Latin1BinToOtherWindowsBin", "Latin1_General_BIN", "Cyrillic_General_BIN", true),
        new("Latin1BinToBin2", "Latin1_General_BIN", "Japanese_Unicode_BIN2", false),
        new("Latin1Bin2ToBin", "Latin1_General_BIN2", "Cyrillic_General_BIN", false),
        new("OtherLocaleBinToSqlBin", "Cyrillic_General_BIN", "SQL_Latin1_General_CP437_BIN", false),
        new("VersionedBinToSqlBin", "Latin1_General_100_BIN", "SQL_Latin1_General_CP437_BIN", false),
        new("VersionedBin2ToOtherBin2", "Latin1_General_100_BIN2", "Japanese_Unicode_BIN2", false),
    ];

    protected override string Ddl => FullDdl;

    private static string FullDdl =>
        "CREATE TABLE dbo.W (Id INT NOT NULL PRIMARY KEY, "
        + string.Join(", ", Cases.Select(c => $"C_{c.Name} NVARCHAR(10) COLLATE {c.ColumnCollation} NOT NULL")) + ");\nGO\n"
        + string.Concat(Cases.Select(c => $"CREATE INDEX IX_{c.Name} ON dbo.W (C_{c.Name});\n")) + "GO\n"
        + string.Concat(Cases.Select(c =>
            $"CREATE PROCEDURE dbo.P_{c.Name} @p NVARCHAR(10) = N'abc' AS SELECT Id FROM dbo.W WITH (FORCESEEK) WHERE C_{c.Name} = @p COLLATE {c.OperandCollation};\nGO\n"));

    public static TheoryData<string> CaseNames() => [.. Cases.Select(c => c.Name)];

    [Theory]
    [MemberData(nameof(CaseNames))]
    public async Task ScannerForcesAScanExactlyWhereARecollatedBinaryColumnCannotSeek(string name)
    {
        var match = Cases.Single(c => c.Name == name);
        await using var connection = await OpenConnectionAsync();
        var error = await SqlErrorNumberAsync(connection, $"EXEC dbo.P_{name};");
        Assert.Equal(match.Seeks ? null : NoPlanBecauseOfHints, error);

        var report = await EngineAuthoritativeScan.ScanOnAsync(FullDdl, Options, null);
        var flagged = report.FindingsByRuleId.Values.SelectMany(findings => findings).OfType<TypedPredicateFinding>()
            .Any(f => f.Verdict == Verdict.ScanForced && f.SourcePath == $"dbo.P_{name}");

        Assert.Equal(!match.Seeks, flagged);
    }
}

public sealed class WideBinaryRecollationSeekOnDockerTests : WideBinaryRecollationSeekEngineAgreementTests
{
}

public sealed class WideBinaryRecollationSeekOnLatestTests : WideBinaryRecollationSeekEngineAgreementTests
{
    protected override SqlServerOptions Options => SqlServerOptions.LocalDockerLatest;
}
