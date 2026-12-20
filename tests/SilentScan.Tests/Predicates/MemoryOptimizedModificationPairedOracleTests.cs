using SilentScan.Core.Predicates;
using SilentScan.Tests.Support;

namespace SilentScan.Tests.Predicates;

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.ForcedSerialMemoryOptimizedModificationRuleId)]
public sealed class MemoryOptimizedModificationPairedOracleTests : RuleOracle
{
    private const string Fired = "modification-of-a-memory-optimized-table";

    private const string Statement = "EXEC dbo.P;";

    protected override BlankDatabasePool Databases => BlankDatabasePool.MemoryOptimized;

    protected override BlankDatabasePool ScanDatabases => BlankDatabasePool.MemoryOptimized;

    protected override IReadOnlyList<Func<IFinding, IFinding>> ClaimMutations { get; } =
    [
        finding => ((ForcedSerialFinding)finding) with { SourcePath = "dbo.Other" },
        finding => ((ForcedSerialFinding)finding) with { DetailText = "dbo.Missing" },
    ];

    protected override IReadOnlyList<OracleCase> FiringCases { get; } =
    [
        new(Fired, Module(" WITH (MEMORY_OPTIMIZED = ON, DURABILITY = SCHEMA_ONLY)", ", INDEX ix NONCLUSTERED (Grp)"), Statement),
    ];

    protected override IReadOnlyList<SilentCase> SilentCases { get; } =
    [
        new(new("modification-of-a-disk-table", Module(string.Empty, string.Empty), Statement), Fired, OwnSetup: true),
    ];

    private static string Module(string options, string index) =>
        "CREATE TABLE dbo.BigTable (Id INT NOT NULL, Grp INT NOT NULL);\nGO\n"
        + "INSERT INTO dbo.BigTable SELECT TOP (200000) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)), ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) % 100 FROM sys.all_objects a CROSS JOIN sys.all_objects b;\nGO\n"
        + "CREATE TABLE dbo.Totals (Grp INT NOT NULL, Cnt INT NOT NULL" + index + ")" + options + ";\nGO\n"
        + "CREATE PROCEDURE dbo.P AS BEGIN INSERT INTO dbo.Totals (Grp, Cnt) SELECT a.Grp, COUNT(*) FROM dbo.BigTable a JOIN dbo.BigTable b ON a.Id = b.Id + 0 GROUP BY a.Grp OPTION (USE HINT('ENABLE_PARALLEL_PLAN_PREFERENCE')); END\nGO\n";
}
