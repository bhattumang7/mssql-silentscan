using SilentScan.Core.Predicates;
using SilentScan.Tests.Support;

namespace SilentScan.Tests.Predicates;

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.ForcedSerialRowCountLimitForcesSerialInsertRuleId)]
public sealed class RowCountLimitForcesSerialInsertPairedOracleTests : RuleOracle
{
    private const string Fired = "insert-under-set-rowcount";

    private const string Setup = """
        CREATE TABLE dbo.Big (Id INT NOT NULL, Grp INT NOT NULL, P CHAR(50) NOT NULL DEFAULT 'x');
        GO
        CREATE TABLE dbo.H (Id INT NOT NULL, Grp INT NOT NULL, P CHAR(50) NOT NULL);
        GO
        INSERT INTO dbo.Big (Id, Grp) SELECT TOP (100000) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)), ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) % 100 FROM sys.all_objects a CROSS JOIN sys.all_objects b;
        GO
        UPDATE STATISTICS dbo.Big WITH FULLSCAN;
        GO
        """;

    private const string Insert = "INSERT INTO dbo.H WITH (TABLOCK) SELECT a.Id, a.Grp, a.P FROM dbo.Big AS a JOIN dbo.Big AS b ON a.Id = b.Id + 0 OPTION (USE HINT('ENABLE_PARALLEL_PLAN_PREFERENCE'));";

    protected override IReadOnlyList<Func<IFinding, IFinding>> ClaimMutations { get; } =
    [
        finding => ((ForcedSerialFinding)finding) with { DetailText = "dbo.Missing" },
    ];

    protected override IReadOnlyList<OracleCase> FiringCases { get; } =
    [
        new("insert-under-set-rowcount-in-a-nested-block", Module("SET ROWCOUNT 1000000000;").Replace(Insert, "IF OBJECT_ID(N'dbo.H') IS NOT NULL BEGIN " + Insert + " END", StringComparison.Ordinal), "EXEC dbo.P;", Fired),
        new(Fired, Module("SET ROWCOUNT 1000000000;"), "EXEC dbo.P;"),
        new("insert-of-a-union-under-set-rowcount", Setup + "\nCREATE PROCEDURE dbo.P AS BEGIN\nSET ROWCOUNT 1000000000;\nINSERT INTO dbo.H WITH (TABLOCK) SELECT a.Id, a.Grp, a.P FROM dbo.Big AS a JOIN dbo.Big AS b ON a.Id = b.Id + 0 UNION ALL SELECT a.Id, a.Grp, a.P FROM dbo.Big AS a JOIN dbo.Big AS b ON a.Id = b.Id + 1 OPTION (USE HINT('ENABLE_PARALLEL_PLAN_PREFERENCE'));\nEND\nGO\n", "EXEC dbo.P;", Fired),
    ];

    protected override IReadOnlyList<SilentCase> SilentCases { get; } =
    [
        new(new("insert-after-set-rowcount-zero-in-a-branch", Module("SET ROWCOUNT 1000000000; IF OBJECT_ID(N'dbo.H') IS NOT NULL SET ROWCOUNT 0;"), "EXEC dbo.P;", "insert-after-set-rowcount-zero"), Fired, OwnSetup: true),
        new(new("insert-under-set-rowcount-without-tablock", Module("SET ROWCOUNT 1000000000;").Replace(" WITH (TABLOCK)", string.Empty, StringComparison.Ordinal), "EXEC dbo.P;"), Fired, OwnSetup: true),
        new(new("insert-after-set-rowcount-zero", Module("SET ROWCOUNT 1000000000; SET ROWCOUNT 0;"), "EXEC dbo.P;"), Fired, OwnSetup: true),
    ];

    private static string Module(string limit) =>
        Setup + "\nCREATE PROCEDURE dbo.P AS BEGIN\n" + limit + "\n" + Insert + "\nEND\nGO\n";
}
