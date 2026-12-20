using SilentScan.Core.Predicates;
using SilentScan.Tests.Support;

namespace SilentScan.Tests.Predicates;

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.ForcedSerialIdentityIntoSerialInsertRuleId)]
public sealed class IdentityIntoSerialInsertPairedOracleTests : RuleOracle
{
    private const string Base = """
        CREATE TABLE dbo.BigTable (Id INT NOT NULL, Grp INT NOT NULL, Val VARCHAR(100) NOT NULL);
        GO
        INSERT INTO dbo.BigTable (Id, Grp, Val)
        SELECT TOP (60000) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)), ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) % 100, REPLICATE('x', 50)
        FROM sys.all_objects a CROSS JOIN sys.all_objects b;
        GO
        """;

    private const string Join = "FROM dbo.BigTable a JOIN dbo.BigTable b ON a.Id = b.Id + 0";

    private const string Prefer = "USE HINT('ENABLE_PARALLEL_PLAN_PREFERENCE')";

    private const string IdentityInto = "identity-select-into-over-a-join";

    private const string Statement = "EXEC dbo.P;";

    protected override IReadOnlyList<Func<IFinding, IFinding>> ClaimMutations { get; } =
    [
        finding => ((ForcedSerialFinding)finding) with { SourcePath = "dbo.Other" },
    ];

    protected override IReadOnlyList<OracleCase> FiringCases { get; } =
    [
        new(IdentityInto, Module($"SELECT IDENTITY(INT, 1, 1) AS Rid, a.Grp INTO #X {Join} OPTION ({Prefer});"), Statement),
        new("identity-select-into-over-one-table", Module($"SELECT IDENTITY(INT, 1, 1) AS Rid, a.Grp INTO #X FROM dbo.BigTable a WHERE a.Grp >= 0 OPTION ({Prefer});").Replace("TOP (60000)", "TOP (1500000)", StringComparison.Ordinal), Statement, IdentityInto),
    ];

    protected override IReadOnlyList<SilentCase> SilentCases { get; } =
    [
        new(new("maxdop-1-hint", Module($"SELECT IDENTITY(INT, 1, 1) AS Rid, a.Grp INTO #X {Join} OPTION (MAXDOP 1, {Prefer});"), Statement), IdentityInto, OwnSetup: true),
    ];

    private static string Module(string select) =>
        Base + $"\nCREATE PROCEDURE dbo.P AS BEGIN {select} END\nGO\n";
}
