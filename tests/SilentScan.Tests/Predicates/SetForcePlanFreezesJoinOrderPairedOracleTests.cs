using SilentScan.Core.Predicates;
using SilentScan.Tests.Support;

namespace SilentScan.Tests.Predicates;

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.ControlFlowRiskSetForcePlanFreezesJoinOrderRuleId)]
public sealed class SetForcePlanFreezesJoinOrderPairedOracleTests : RuleOracle
{
    private const string Fired = "forceplan-on";

    private const string Statement = "EXEC dbo.P;";

    protected override IReadOnlyList<Func<IFinding, IFinding>> ClaimMutations { get; } =
    [
        finding => ((ControlFlowRiskFinding)finding) with { SourcePath = "dbo.Other" },
    ];

    protected override IReadOnlyList<OracleCase> FiringCases { get; } =
    [
        new(Fired, Module("ON"), Statement),
    ];

    protected override IReadOnlyList<SilentCase> SilentCases { get; } =
    [
        new(new("forceplan-off", Module("OFF"), Statement), Fired, OwnSetup: true),
    ];

    private static string Module(string setting) =>
        "CREATE TABLE dbo.Big (Id INT NOT NULL PRIMARY KEY, SmallId INT NOT NULL, INDEX IX (SmallId));\nCREATE TABLE dbo.Small (Id INT NOT NULL PRIMARY KEY, Code INT NOT NULL);\nGO\n"
        + "INSERT INTO dbo.Small (Id, Code) SELECT TOP (100) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)), ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) FROM sys.all_objects;\nINSERT INTO dbo.Big (Id, SmallId) SELECT TOP (20000) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)), ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) % 100 + 1 FROM sys.all_objects AS a CROSS JOIN sys.all_objects AS b;\nGO\n"
        + $"CREATE PROCEDURE dbo.P AS BEGIN\nSET FORCEPLAN {setting};\nSELECT b.Id FROM dbo.Big AS b JOIN dbo.Small AS s ON s.Id = b.SmallId WHERE s.Code = 7;\nEND\nGO\n";
}
