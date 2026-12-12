using SilentScan.Core.Predicates;
using SilentScan.Tests.Support;

namespace SilentScan.Tests.Predicates;

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.Tier1PartitionEliminationLostRuleId)]
public sealed class PartitionEliminationColocatedJoinPairedOracleTests : RuleOracle
{
    private const string ColocatedJoinWrapped = "colocated-join-wrapped-partitioning-column";

    private const string Setup = """
        CREATE PARTITION FUNCTION PfRight (INT) AS RANGE RIGHT FOR VALUES (10, 20, 30);
        GO
        CREATE PARTITION SCHEME PsRight AS PARTITION PfRight ALL TO ([PRIMARY]);
        GO
        CREATE TABLE dbo.R (KR INT NOT NULL, V INT NOT NULL, Pad CHAR(200) NOT NULL DEFAULT 'x') ON PsRight (KR);
        CREATE CLUSTERED INDEX CX_R ON dbo.R (KR) ON PsRight (KR);
        CREATE TABLE dbo.O (P INT NOT NULL, K INT NOT NULL, Pad CHAR(200) NOT NULL DEFAULT 'x') ON PsRight (P);
        CREATE CLUSTERED INDEX CX_O ON dbo.O (P) ON PsRight (P);
        CREATE TABLE dbo.U (KU INT NOT NULL, VU INT NOT NULL, Pad CHAR(200) NOT NULL DEFAULT 'x');
        CREATE CLUSTERED INDEX CX_U ON dbo.U (KU);
        GO
        INSERT INTO dbo.R (KR, V) SELECT TOP (2000) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) % 40, ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) % 7 FROM sys.all_objects a CROSS JOIN sys.all_objects b;
        INSERT INTO dbo.O (P, K) SELECT KR, V FROM dbo.R;
        INSERT INTO dbo.U (KU, VU) SELECT KR, V FROM dbo.R;
        GO
        """;

    protected override int? MinimumCompatibilityLevel => 150;

    protected override IReadOnlyList<string> ScannerOnlyForms => [StatementForms.Procedure, StatementForms.View];

    protected override IReadOnlyList<Func<IFinding, IFinding>> ClaimMutations { get; } =
    [
        finding => ((SargabilityFinding)finding) with { TableQualifiedName = "dbo.Other" },
        finding => ((SargabilityFinding)finding) with { PredicateFragmentText = null },
        finding => ((SargabilityFinding)finding) with { ColumnName = "V" },
    ];

    protected override IReadOnlyList<OracleCase> FiringCases { get; } =
    [
        new(ColocatedJoinWrapped, Setup, "SELECT V FROM dbo.R JOIN dbo.O ON ABS(KR) = P WHERE P = 15;"),
        new("join-to-unpartitioned-table-with-filter", Setup, "SELECT V FROM dbo.R JOIN dbo.U ON ABS(KR) = KU WHERE KU = 15;", ColocatedJoinWrapped),
    ];

    protected override IReadOnlyList<SilentCase> SilentCases { get; } =
    [
        new(new("unfiltered-join", Setup, "SELECT V FROM dbo.R JOIN dbo.O ON ABS(KR) = P;"), ColocatedJoinWrapped),
        new(new("bare-predicate-beside-join-wrapper", Setup, "SELECT V FROM dbo.R JOIN dbo.O ON ABS(KR) = P AND KR = P WHERE P = 15;"), ColocatedJoinWrapped),
        new(new("non-sargable-partner-filter", Setup, "SELECT V FROM dbo.R JOIN dbo.O ON ABS(KR) = P WHERE P <> 15;"), ColocatedJoinWrapped),
    ];
}
