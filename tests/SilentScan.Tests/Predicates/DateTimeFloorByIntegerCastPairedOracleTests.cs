using SilentScan.Core.Predicates;
using SilentScan.Tests.Support;

namespace SilentScan.Tests.Predicates;

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.ControlFlowRiskDateTimeFloorByIntegerCastRuleId)]
public sealed class DateTimeFloorByIntegerCastPairedOracleTests : RuleOracle
{
    private const string DateTimeRoundTrip = "datetime-cast-to-int-and-back";

    private const string Statement = "EXEC dbo.P;";

    protected override IReadOnlyList<Func<IFinding, IFinding>> ClaimMutations { get; } =
    [
        finding => ((ControlFlowRiskFinding)finding) with { SourcePath = "dbo.Other" },
        finding => ((ControlFlowRiskFinding)finding) with { RewritableFragmentText = "CAST(CAST(Never AS INT) AS DATETIME)" },
    ];

    protected override IReadOnlyList<OracleCase> FiringCases { get; } =
    [
        new(DateTimeRoundTrip, Module("CAST(CAST(Dt AS INT) AS DATETIME)"), Statement),
        new("smalldatetime-cast-to-int-and-back", Module("CAST(CAST(Sdt AS INT) AS SMALLDATETIME)"), Statement),
        new("convert-to-int-and-back", Module("CONVERT(DATETIME, CONVERT(INT, Dt))"), Statement),
    ];

    protected override IReadOnlyList<SilentCase> SilentCases { get; } =
    [
        new(new("datetime-cast-to-date", Module("CAST(Dt AS DATE)"), Statement), DateTimeRoundTrip, OwnSetup: true),
        new(new("datetime-floor-through-float", Module("CAST(FLOOR(CAST(Dt AS FLOAT)) AS DATETIME)"), Statement), DateTimeRoundTrip, OwnSetup: true),
        new(new("integer-column-cast-to-datetime", Module("CAST(CAST(N AS INT) AS DATETIME)"), Statement), DateTimeRoundTrip, OwnSetup: true),
    ];

    private static string Module(string expression) =>
        "CREATE TABLE dbo.T (I INT NOT NULL, Dt DATETIME NOT NULL, Sdt SMALLDATETIME NOT NULL, N INT NOT NULL);\nGO\n"
        + "INSERT INTO dbo.T (I, Dt, Sdt, N) VALUES (1, '2024-03-05T12:00:00.003', '2024-03-05T12:30:00', 40000), (2, '2024-03-05T11:59:59.990', '2024-03-05T11:00:00', 40001);\nGO\n"
        + $"CREATE PROCEDURE dbo.P AS BEGIN\nSELECT I, {expression} AS V FROM dbo.T ORDER BY I;\nEND\nGO\n";
}
