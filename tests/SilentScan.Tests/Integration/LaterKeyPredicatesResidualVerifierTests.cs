using SilentScan.Core.Predicates;
using SilentScan.Tests.Support;
using SilentScan.Verify.Oracle;

namespace SilentScan.Tests.Integration;

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.LaterKeyPredicatesResidualRuleId)]
public sealed class LaterKeyPredicatesResidualVerifierTests : OracleTestFixture
{
    private const string Source = "dbo.P";

    protected override string Ddl => """
        CREATE TABLE dbo.Mixed (Id INT NOT NULL PRIMARY KEY, A INT NOT NULL, B INT NOT NULL, C INT NOT NULL, Pad CHAR(100) NOT NULL DEFAULT 'x');
        CREATE INDEX IX_Mixed ON dbo.Mixed (A ASC, B DESC, C ASC);
        GO
        CREATE TABLE dbo.Ranged (Id INT NOT NULL PRIMARY KEY, A INT NOT NULL, B INT NOT NULL, C INT NOT NULL, Pad CHAR(100) NOT NULL DEFAULT 'x');
        CREATE INDEX IX_Ranged ON dbo.Ranged (A, B, C);
        GO
        CREATE TABLE dbo.KeyedHeap (A INT NOT NULL, B INT NOT NULL, C INT NOT NULL, Pad CHAR(100) NOT NULL DEFAULT 'x', CONSTRAINT PK_KeyedHeap PRIMARY KEY CLUSTERED (A ASC, B DESC, C ASC));
        GO
        INSERT INTO dbo.Mixed (Id, A, B, C)
        SELECT TOP (60000) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)), ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) % 100,
               (ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) / 100) % 100, (ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) / 7) % 50
        FROM sys.all_objects a CROSS JOIN sys.all_objects b;
        INSERT INTO dbo.Ranged (Id, A, B, C) SELECT Id, A, B, C FROM dbo.Mixed;
        INSERT INTO dbo.KeyedHeap (A, B, C) SELECT A, B, Id FROM dbo.Mixed;
        UPDATE STATISTICS dbo.Mixed WITH FULLSCAN;
        UPDATE STATISTICS dbo.Ranged WITH FULLSCAN;
        UPDATE STATISTICS dbo.KeyedHeap WITH FULLSCAN;
        GO
        """;

    private static LaterKeyPredicatesResidualFinding Direction(string table, string index, bool clustered = false) =>
        new(
            LaterKeyPredicatesResidualCause.OppositeDirectionAfterPointList, table, index, ["A", "B", "C"], [false, true, false], [], clustered,
            "A", ["B"], Source, 1, 1);

    private static LaterKeyPredicatesResidualFinding AfterRange(string table, string index) =>
        new(LaterKeyPredicatesResidualCause.PredicateAfterRangeColumn, table, index, ["A", "B", "C"], [false, false, false], [], false, "A", ["B"], Source, 1, 1);

    private Task<EngineVerification> VerifyAsync(LaterKeyPredicatesResidualFinding finding, string statement) =>
        new LaterKeyPredicatesResidualVerifier().VerifyAsync(Options, DatabaseName, finding, statement);

    private static void AssertVerdict(EngineVerdict expected, EngineVerification result) =>
        Assert.True(result.Verdict == expected, $"{result.Verdict}: {result.Detail}");

    [Fact]
    public async Task OppositeDirectionBehindAList_ConfirmedWhenTheAllAscendingProbeSeeksTheLaterColumn()
    {
        AssertVerdict(EngineVerdict.Confirmed, await VerifyAsync(Direction("dbo.Mixed", "IX_Mixed"), "SELECT Id FROM dbo.Mixed WHERE A IN (1, 2) AND B > 5;"));
    }

    [Fact]
    public async Task RangeBeforeAnEquality_ConfirmedWhenTheReorderedProbeSeeksTheEquality()
    {
        AssertVerdict(EngineVerdict.Confirmed, await VerifyAsync(AfterRange("dbo.Ranged", "IX_Ranged"), "SELECT Id FROM dbo.Ranged WHERE A > 90 AND B = 5;"));
    }

    [Fact]
    public async Task ClusteredIndexKey_ConfirmedWhenTheProbeHoldsEveryOtherColumn()
    {
        AssertVerdict(
            EngineVerdict.Confirmed,
            await VerifyAsync(Direction("dbo.KeyedHeap", "PK_KeyedHeap", clustered: true), "SELECT A, B, C, Pad FROM dbo.KeyedHeap WHERE A IN (1, 2) AND B > 5;"));
    }

    [Fact]
    public async Task StatementThatAlreadySeeksTheLaterColumn_IsRefuted()
    {
        AssertVerdict(EngineVerdict.Refuted, await VerifyAsync(Direction("dbo.Mixed", "IX_Mixed"), "SELECT Id FROM dbo.Mixed WHERE A = 1 AND B > 5;"));
    }

    [Fact]
    public async Task ClaimNamingAColumnTheStatementNeverFiltersOn_IsRefuted()
    {
        var claim = Direction("dbo.Mixed", "IX_Mixed") with { ResidualColumnNames = ["C"] };

        AssertVerdict(EngineVerdict.Refuted, await VerifyAsync(claim, "SELECT Id FROM dbo.Mixed WHERE A IN (1, 2) AND B > 5;"));
    }

    [Fact]
    public async Task StatementThatNeverReadsTheTable_IsNotDecided()
    {
        AssertVerdict(EngineVerdict.NotDecided, await VerifyAsync(Direction("dbo.Mixed", "IX_Mixed"), "SELECT 1;"));
    }

    [Fact]
    public async Task FindingThatNamesAColumnTheProbeCannotAddress_IsNotDecided()
    {
        var claim = Direction("dbo.Mixed", "IX_Mixed") with { IndexKeyColumns = ["A", "B C", "C"] };

        AssertVerdict(EngineVerdict.NotDecided, await VerifyAsync(claim, "SELECT Id FROM dbo.Mixed WHERE A IN (1, 2) AND B > 5;"));
    }

    [Fact]
    public async Task FindingWithNoResidualColumn_IsNotDecided()
    {
        var claim = Direction("dbo.Mixed", "IX_Mixed") with { ResidualColumnNames = [] };

        AssertVerdict(EngineVerdict.NotDecided, await VerifyAsync(claim, "SELECT Id FROM dbo.Mixed WHERE A IN (1, 2) AND B > 5;"));
    }

    [Fact]
    public async Task EveryVerdict_LeavesNoProbeIndexBehind()
    {
        await VerifyAsync(Direction("dbo.Mixed", "IX_Mixed"), "SELECT Id FROM dbo.Mixed WHERE A IN (1, 2) AND B > 5;");
        await VerifyAsync(AfterRange("dbo.Ranged", "IX_Ranged"), "SELECT Id FROM dbo.Ranged WHERE A > 90 AND B = 5;");

        Assert.Equal(0, await ScalarAsync<int>("SELECT COUNT(*) FROM sys.indexes WHERE name = N'silentscan_probe_index';"));
    }
}
