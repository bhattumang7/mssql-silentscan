using SilentScan.Core.Predicates;
using SilentScan.Tests.Support;

namespace SilentScan.Tests.Predicates;

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.HashIndexKeyPartlyBoundRuleId)]
public sealed class HashIndexKeyPartlyBoundPairedOracleTests : RuleOracle
{
    private const string Firing = "key-column-unconstrained";

    private const string Setup =
        """
        CREATE TABLE dbo.T (Id INT NOT NULL PRIMARY KEY NONCLUSTERED, A INT NOT NULL, B INT NOT NULL,
            INDEX IX_AB NONCLUSTERED HASH (A, B) WITH (BUCKET_COUNT = 1024))
        WITH (MEMORY_OPTIMIZED = ON, DURABILITY = SCHEMA_ONLY);
        """;

    protected override BlankDatabasePool Databases => BlankDatabasePool.MemoryOptimized;

    protected override BlankDatabasePool ScanDatabases => BlankDatabasePool.MemoryOptimized;

    protected override IReadOnlyList<string> ScannerOnlyForms => [StatementForms.Procedure, StatementForms.View, StatementForms.DynamicSql];

    protected override IReadOnlyList<Func<IFinding, IFinding>> ClaimMutations { get; } =
    [
        finding => ((CompositeIndexLeadingColumnFinding)finding) with { IndexName = "IX_Other" },
        finding => ((CompositeIndexLeadingColumnFinding)finding) with { TableQualifiedName = "dbo.Other" },
    ];

    protected override IReadOnlyList<OracleCase> FiringCases { get; } =
    [
        new(Firing, Setup, "SELECT Id FROM dbo.T WHERE A = 1;"),
        new("key-column-only-ranged", Setup, "SELECT Id FROM dbo.T WHERE A = 1 AND B > 0;"),
        new("key-column-gte-ranged", Setup, "SELECT Id FROM dbo.T WHERE A = 1 AND B >= 0;"),
        new("key-column-between-ranged", Setup, "SELECT Id FROM dbo.T WHERE A = 1 AND B BETWEEN 0 AND 10;"),
    ];

    protected override IReadOnlyList<SilentCase> SilentCases { get; } =
    [
        new(new("every-key-bound", Setup, "SELECT Id FROM dbo.T WHERE A = 1 AND B = 1;"), Firing),
        new(new("another-index-seeks", Setup, "SELECT Id FROM dbo.T WHERE A = 1 AND Id = 1;"), Firing),
    ];
}
