using SilentScan.Core.Predicates;
using SilentScan.Tests.Support;

namespace SilentScan.Tests.Predicates;

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.ForcedSerialUpdatingWritebackVariableRuleId)]
public sealed class UpdatingWritebackVariablePairedOracleTests : RuleOracle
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

    private const string Accumulated = "variable-accumulated-over-a-join";

    private const string Statement = "EXEC dbo.P;";

    protected override IReadOnlyList<Func<IFinding, IFinding>> ClaimMutations { get; } =
    [
        finding => ((ForcedSerialFinding)finding) with { SourcePath = "dbo.Other" },
        finding => ((ForcedSerialFinding)finding) with { DetailText = "@missing" },
    ];

    protected override IReadOnlyList<OracleCase> FiringCases { get; } =
    [
        new(Accumulated, Module($"SELECT @v = @v + a.Id {Join} OPTION (MAXDOP 0, {Prefer});"), Statement),
    ];

    protected override IReadOnlyList<SilentCase> SilentCases { get; } =
    [
        new(new("maxdop-1-hint", Module($"SELECT @v = @v + a.Id {Join} OPTION (MAXDOP 1, {Prefer});"), Statement), Accumulated, OwnSetup: true),    ];

    private static string Module(string select) =>
        Base + $"\nCREATE PROCEDURE dbo.P AS BEGIN DECLARE @v BIGINT = 0; {select} END\nGO\n";
}
