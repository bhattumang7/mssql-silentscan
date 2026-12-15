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
        new("variable-cast-to-int-and-back", Procedure("DECLARE @v DATETIME = '2024-03-05T13:00:00'; SELECT CAST(CAST(@v AS INT) AS DATETIME) AS V;"), Statement),
        new("expression-cast-to-int-and-back", Module("CAST(CAST(DATEADD(MINUTE, 1, Dt) AS INT) AS DATETIME)"), Statement),
        new("day-number-added-to-day-zero", Module("DATEADD(DAY, CAST(Dt AS INT), 0)"), Statement),
        new("datetime-cast-to-bigint-and-back", Module("CAST(CAST(Dt AS BIGINT) AS DATETIME)"), Statement),
        new("smalldatetime-cast-to-bigint-and-back", Module("CAST(CAST(Sdt AS BIGINT) AS SMALLDATETIME)"), Statement),
        new("datetime-cast-to-whole-decimal-and-back", Module("CAST(CAST(Dt AS DECIMAL(10, 0)) AS DATETIME)"), Statement),
        new("datetime-converted-to-default-numeric-and-back", Module("CONVERT(DATETIME, CONVERT(NUMERIC, Dt))"), Statement),
        new("whole-decimal-day-number-added-to-day-zero", Module("DATEADD(DAY, CAST(Dt AS DECIMAL(10, 0)), 0)"), Statement),
    ];

    protected override IReadOnlyList<SilentCase> SilentCases { get; } =
    [
        new(new("datetime-cast-to-date", Module("CAST(Dt AS DATE)"), Statement), DateTimeRoundTrip, OwnSetup: true),
        new(new("datetime-floor-through-float", Module("CAST(FLOOR(CAST(Dt AS FLOAT)) AS DATETIME)"), Statement), DateTimeRoundTrip, OwnSetup: true),
        new(new("integer-column-cast-to-datetime", Module("CAST(CAST(N AS INT) AS DATETIME)"), Statement), DateTimeRoundTrip, OwnSetup: true),
        new(new("midnight-value-cast-to-int-and-back", Module("CAST(CAST(DATEADD(DAY, DATEDIFF(DAY, 0, Dt), 0) AS INT) AS DATETIME)"), Statement), DateTimeRoundTrip, OwnSetup: true),
        new(new("whole-day-count-added-to-day-zero", Module("DATEADD(DAY, DATEDIFF(DAY, 0, Dt), 0)"), Statement), DateTimeRoundTrip, OwnSetup: true),
    ];

    private static string Procedure(string body) => $"CREATE PROCEDURE dbo.P AS BEGIN\n{body}\nEND\nGO\n";

    private static string Module(string expression) =>
        "CREATE TABLE dbo.T (I INT NOT NULL, Dt DATETIME NOT NULL, Sdt SMALLDATETIME NOT NULL, N INT NOT NULL);\nGO\n"
        + "INSERT INTO dbo.T (I, Dt, Sdt, N) VALUES (1, '2024-03-05T12:00:00.003', '2024-03-05T12:30:00', 40000), (2, '2024-03-05T11:59:59.990', '2024-03-05T11:00:00', 40001);\nGO\n"
        + $"CREATE PROCEDURE dbo.P AS BEGIN\nSELECT I, {expression} AS V FROM dbo.T ORDER BY I;\nEND\nGO\n";
}
