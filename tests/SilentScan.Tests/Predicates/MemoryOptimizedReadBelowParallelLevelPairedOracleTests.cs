using SilentScan.Core.Predicates;
using SilentScan.Tests.Support;

namespace SilentScan.Tests.Predicates;

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.ForcedSerialMemoryOptimizedReadBelowParallelLevelRuleId)]
public sealed class MemoryOptimizedReadBelowParallelLevelPairedOracleTests : RuleOracle
{
    private const string Fired = "select-from-a-memory-optimized-table";

    private const string Statement = "EXEC dbo.P;";

    protected override BlankDatabasePool Databases => BlankDatabasePool.MemoryOptimized;

    protected override BlankDatabasePool ScanDatabases => BlankDatabasePool.MemoryOptimized;

    protected override int? MaximumCompatibilityLevel => 120;

    protected override IReadOnlyList<Func<IFinding, IFinding>> ClaimMutations { get; } =
    [
        finding => ((ForcedSerialFinding)finding) with { SourcePath = "dbo.Other" },
        finding => ((ForcedSerialFinding)finding) with { DetailText = "dbo.Missing" },
    ];

    protected override IReadOnlyList<OracleCase> FiringCases { get; } =
    [
        new(Fired, Module("dbo.Fast AS a WITH (SNAPSHOT)", string.Empty), Statement),
    ];

    protected override IReadOnlyList<SilentCase> SilentCases { get; } =
    [
        new(new("select-from-a-disk-table", Module("dbo.BigTable AS a", string.Empty), Statement), Fired, OwnSetup: true),
        new(new("select-from-a-memory-optimized-table-with-maxdop-1", Module("dbo.Fast AS a WITH (SNAPSHOT)", ", MAXDOP 1"), Statement), Fired, OwnSetup: true),
    ];

    private static string Module(string source, string hint) =>
        "CREATE TABLE dbo.BigTable (Id INT NOT NULL, Grp INT NOT NULL);\nGO\n"
        + "INSERT INTO dbo.BigTable SELECT TOP (200000) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)), ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) % 100 FROM sys.all_objects a CROSS JOIN sys.all_objects b;\nGO\n"
        + "CREATE TABLE dbo.Fast (Id INT NOT NULL, Grp INT NOT NULL, INDEX ix NONCLUSTERED (Grp)) WITH (MEMORY_OPTIMIZED = ON, DURABILITY = SCHEMA_ONLY);\nGO\n"
        + "INSERT INTO dbo.Fast SELECT Id, Grp FROM dbo.BigTable;\nGO\n"
        + "CREATE PROCEDURE dbo.P AS BEGIN SELECT a.Grp, COUNT(*) FROM " + source + " JOIN dbo.BigTable AS b ON a.Id = b.Id + 0 GROUP BY a.Grp OPTION (USE HINT('ENABLE_PARALLEL_PLAN_PREFERENCE')" + hint + "); END\nGO\n";
}
