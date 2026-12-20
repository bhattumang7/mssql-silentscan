using SilentScan.Core.Predicates;
using SilentScan.Tests.Support;

namespace SilentScan.Tests.Predicates;

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.ControlFlowRiskChangeTrackingMaskWithoutColumnTrackingRuleId)]
public sealed class ChangeTrackingMaskWithoutColumnTrackingPairedOracleTests : RuleOracle
{
    private const string Fired = "mask-of-a-table-tracked-without-column-updates";

    private const string Statement = "EXEC dbo.P;";

    protected override IReadOnlyList<Func<IFinding, IFinding>> ClaimMutations { get; } =
    [
        finding => ((ControlFlowRiskFinding)finding) with { SourcePath = "dbo.Other" },
        finding => ((ControlFlowRiskFinding)finding) with { RewritableFragmentText = "NeverWritten()" },
    ];

    protected override IReadOnlyList<OracleCase> FiringCases { get; } =
    [
        new(Fired, Module("OFF"), Statement),
    ];

    protected override IReadOnlyList<SilentCase> SilentCases { get; } =
    [
        new(new("mask-of-a-table-tracked-with-column-updates", Module("ON"), Statement), Fired, OwnSetup: true),
    ];

    private static string Module(string columns) =>
        "ALTER DATABASE CURRENT SET CHANGE_TRACKING = ON;\nGO\n"
        + "CREATE TABLE dbo.Items (Id INT NOT NULL PRIMARY KEY, Price INT NOT NULL, Note INT NOT NULL);\nGO\n"
        + "ALTER TABLE dbo.Items ENABLE CHANGE_TRACKING WITH (TRACK_COLUMNS_UPDATED = " + columns + ");\nGO\n"
        + "INSERT INTO dbo.Items VALUES (1, 10, 0), (2, 20, 0);\nGO\n"
        + "CREATE PROCEDURE dbo.P AS BEGIN\nSELECT c.Id, CHANGE_TRACKING_IS_COLUMN_IN_MASK(COLUMNPROPERTY(OBJECT_ID('dbo.Items'), 'Price', 'ColumnId'), c.SYS_CHANGE_COLUMNS) AS PriceChanged FROM CHANGETABLE(CHANGES dbo.Items, 1) AS c WHERE c.SYS_CHANGE_OPERATION = 'U' ORDER BY c.Id;\nEND\nGO\n";
}
