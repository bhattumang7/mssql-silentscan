using SilentScan.Core.Predicates;
using SilentScan.Tests.Support;

namespace SilentScan.Tests.Predicates;

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.ControlFlowRiskBulkInsertSkipsTriggersRuleId)]
public sealed class BulkInsertSkipsTriggersPairedOracleTests : RuleOracle
{
    private const string Statement = "EXEC dbo.P;";

    protected override IReadOnlyList<Func<IFinding, IFinding>> ClaimMutations { get; } =
    [
        finding => ((ControlFlowRiskFinding)finding) with { SourcePath = "dbo.Other" },
        finding => ((ControlFlowRiskFinding)finding) with { RewritableFragmentText = "NeverWritten()" },
    ];

    protected override IReadOnlyList<OracleCase> FiringCases { get; } =
    [
        new("load-into-a-table-with-a-trigger", Module("BULK INSERT dbo.T FROM '/etc/hostname'"), Statement),
    ];

    protected override IReadOnlyList<SilentCase> SilentCases { get; } =
    [
        new(new("fire-triggers-given", Module("BULK INSERT dbo.T FROM '/etc/hostname' WITH (FIRE_TRIGGERS)"), Statement), "load-into-a-table-with-a-trigger", OwnSetup: true),
        new(new("table-without-a-trigger", Module("BULK INSERT dbo.Plain FROM '/etc/hostname'"), Statement), "load-into-a-table-with-a-trigger", OwnSetup: true),
    ];

    private static string Module(string expression) =>
        "CREATE TABLE dbo.T (Line VARCHAR(200) NOT NULL);\nCREATE TABLE dbo.Plain (Line VARCHAR(200) NOT NULL);\nCREATE TABLE dbo.Audit (N INT NOT NULL);\nGO\nCREATE TRIGGER dbo.TrT ON dbo.T AFTER INSERT AS INSERT dbo.Audit SELECT COUNT(*) FROM inserted;\nGO\n"
        + $"CREATE PROCEDURE dbo.P AS BEGIN\n{expression};\nSELECT COUNT(*) FROM dbo.Audit;\nEND\nGO\n";
}
