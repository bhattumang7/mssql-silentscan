using SilentScan.Core.Predicates;
using SilentScan.Tests.Support;

namespace SilentScan.Tests.Predicates;

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.Tier1PartitionedViewMemberEliminationLostRuleId)]
public sealed class PartitionedViewMemberEliminationLostPairedOracleTests : RuleOracle
{
    private const string FunctionWrapped = "function-wrapped-partitioned-view-column";

    private const string ArithmeticWrapped = "arithmetic-on-partitioned-view-column";

    private const string Setup = """
        CREATE TABLE dbo.M0 (K INT NOT NULL CHECK (K BETWEEN 0 AND 9), V INT NOT NULL, Pad CHAR(200) NOT NULL DEFAULT 'x');
        CREATE TABLE dbo.M1 (K INT NOT NULL CHECK (K BETWEEN 10 AND 19), V INT NOT NULL, Pad CHAR(200) NOT NULL DEFAULT 'x');
        CREATE TABLE dbo.M2 (K INT NOT NULL CHECK (K BETWEEN 20 AND 29), V INT NOT NULL, Pad CHAR(200) NOT NULL DEFAULT 'x');
        CREATE TABLE dbo.M3 (K INT NOT NULL CHECK (K BETWEEN 30 AND 39), V INT NOT NULL, Pad CHAR(200) NOT NULL DEFAULT 'x');
        CREATE TABLE dbo.N0 (K INT NOT NULL, V INT NOT NULL, Pad CHAR(200) NOT NULL DEFAULT 'x');
        CREATE TABLE dbo.N1 (K INT NOT NULL, V INT NOT NULL, Pad CHAR(200) NOT NULL DEFAULT 'x');
        CREATE CLUSTERED INDEX CX_M0 ON dbo.M0 (K);
        CREATE CLUSTERED INDEX CX_M1 ON dbo.M1 (K);
        CREATE CLUSTERED INDEX CX_M2 ON dbo.M2 (K);
        CREATE CLUSTERED INDEX CX_M3 ON dbo.M3 (K);
        GO
        CREATE VIEW dbo.PV AS
        SELECT K, V FROM dbo.M0
        UNION ALL
        SELECT K, V FROM dbo.M1
        UNION ALL
        SELECT K, V FROM dbo.M2
        UNION ALL
        SELECT K, V FROM dbo.M3;
        GO
        CREATE VIEW dbo.UV AS
        SELECT K, V FROM dbo.N0
        UNION ALL
        SELECT K, V FROM dbo.N1;
        GO
        WITH n AS (SELECT TOP (4000) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS r FROM sys.all_objects a CROSS JOIN sys.all_objects b)
        INSERT INTO dbo.M0 (K, V) SELECT r % 10, r % 7 FROM n;
        INSERT INTO dbo.M1 (K, V) SELECT 10 + K, V FROM dbo.M0;
        INSERT INTO dbo.M2 (K, V) SELECT 20 + K, V FROM dbo.M0;
        INSERT INTO dbo.M3 (K, V) SELECT 30 + K, V FROM dbo.M0;
        INSERT INTO dbo.N0 (K, V) SELECT K, V FROM dbo.M0;
        INSERT INTO dbo.N1 (K, V) SELECT 10 + K, V FROM dbo.M0;
        GO
        """;

    protected override IReadOnlyList<string> ScannerOnlyForms => [StatementForms.Procedure, StatementForms.View];

    protected override IReadOnlyList<Func<IFinding, IFinding>> ClaimMutations { get; } =
    [
        finding => ((SargabilityFinding)finding) with { PredicateFragmentText = null },
        finding => ((SargabilityFinding)finding) with { ColumnName = "V" },
        finding => ((SargabilityFinding)finding) with { PredicateFragmentText = "ABS(Z)" },
    ];

    protected override IReadOnlyList<OracleCase> FiringCases { get; } =
    [
        new(FunctionWrapped, Setup, "SELECT V FROM dbo.PV WHERE ABS(K) = 15;"),
        new(ArithmeticWrapped, Setup, "SELECT V FROM dbo.PV WHERE K + 0 BETWEEN 12 AND 18;"),
    ];

    protected override IReadOnlyList<SilentCase> SilentCases { get; } =
    [
        new(new("bare-predicate-beside-the-view-wrapper", Setup, "SELECT V FROM dbo.PV WHERE ABS(K) = 15 AND K = 15;"), FunctionWrapped),
        new(new("value-inside-every-member-constraint", Setup, "SELECT V FROM dbo.PV WHERE ABS(K) < 100;"), FunctionWrapped),
        new(new("no-member-with-a-check-constraint", Setup, "SELECT V FROM dbo.UV WHERE ABS(K) = 15;"), FunctionWrapped),
        new(new("view-column-not-wrapped-by-a-value-comparison", Setup, "SELECT V FROM dbo.PV WHERE ABS(K) <> 15;"), FunctionWrapped),
    ];
}
