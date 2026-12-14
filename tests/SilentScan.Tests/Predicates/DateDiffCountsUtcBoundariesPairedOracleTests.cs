using SilentScan.Core.Predicates;
using SilentScan.Tests.Support;

namespace SilentScan.Tests.Predicates;

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.ControlFlowRiskDateDiffCountsUtcBoundariesRuleId)]
public sealed class DateDiffCountsUtcBoundariesPairedOracleTests : RuleOracle
{
    private const string Statement = "EXEC dbo.P;";

    protected override IReadOnlyList<Func<IFinding, IFinding>> ClaimMutations { get; } =
    [
        finding => ((ControlFlowRiskFinding)finding) with { SourcePath = "dbo.Other" },
        finding => ((ControlFlowRiskFinding)finding) with { RewritableFragmentText = "NeverWritten()" },
    ];

    protected override IReadOnlyList<OracleCase> FiringCases { get; } =
    [
        new("day-with-known-offset", Module("DATEDIFF(DAY, TODATETIMEOFFSET(A1, '-05:00'), TODATETIMEOFFSET(A2, '-05:00'))"), Statement),
        new("year-with-known-offset", Module("DATEDIFF(YEAR, TODATETIMEOFFSET(A1, '-05:00'), TODATETIMEOFFSET(A2, '-05:00'))"), Statement),
        new("quarter-with-known-offset", Module("DATEDIFF(QUARTER, TODATETIMEOFFSET(A1, '-05:00'), TODATETIMEOFFSET(A2, '-05:00'))"), Statement),
        new("month-with-known-offset", Module("DATEDIFF(MONTH, TODATETIMEOFFSET(A1, '-05:00'), TODATETIMEOFFSET(A2, '-05:00'))"), Statement),
        new("week-with-known-offset", Module("DATEDIFF(WEEK, TODATETIMEOFFSET(W1, '-05:00'), TODATETIMEOFFSET(W2, '-05:00'))"), Statement),
        new("positive-offset", Module("DATEDIFF(DAY, TODATETIMEOFFSET(B1, '+10:00'), TODATETIMEOFFSET(B2, '+10:00'))"), Statement),
        new("datediff-big", Module("DATEDIFF_BIG(DAY, TODATETIMEOFFSET(A1, '-05:00'), TODATETIMEOFFSET(A2, '-05:00'))"), Statement),
        new("one-operand-without-offset", Module("DATEDIFF(DAY, TODATETIMEOFFSET(A1, '-05:00'), A2)"), Statement),
        new("switchoffset-operand", Module("DATEDIFF(DAY, SWITCHOFFSET(TODATETIMEOFFSET(A1, '+00:00'), '-05:00'), SWITCHOFFSET(TODATETIMEOFFSET(A2, '+00:00'), '-05:00'))"), Statement),
    ];

    protected override IReadOnlyList<SilentCase> SilentCases { get; } =
    [
        new(new("hour-unit", Module("DATEDIFF(HOUR, TODATETIMEOFFSET(A1, '-05:00'), TODATETIMEOFFSET(A2, '-05:00'))"), Statement), "day-with-known-offset", OwnSetup: true),
        new(new("zero-offset", Module("DATEDIFF(DAY, TODATETIMEOFFSET(A1, '+00:00'), TODATETIMEOFFSET(A2, '+00:00'))"), Statement), "day-with-known-offset", OwnSetup: true),
        new(new("offset-not-statically-known", Module("DATEDIFF(DAY, O1, O2)"), Statement), "day-with-known-offset", OwnSetup: true),
        new(new("no-datetimeoffset-operand", Module("DATEDIFF(DAY, A1, A2)"), Statement), "day-with-known-offset", OwnSetup: true),
    ];

    private static string Module(string expression) =>
        "CREATE TABLE dbo.T (I INT NOT NULL, A1 DATETIME2 NOT NULL, A2 DATETIME2 NOT NULL, W1 DATETIME2 NOT NULL, W2 DATETIME2 NOT NULL, B1 DATETIME2 NOT NULL, B2 DATETIME2 NOT NULL, O1 DATETIMEOFFSET NOT NULL, O2 DATETIMEOFFSET NOT NULL);\nGO\n"
        + "INSERT INTO dbo.T (I, A1, A2, W1, W2, B1, B2, O1, O2) VALUES (1, '2019-12-31 23:00', '2020-01-01 01:00', '2020-01-04 23:00', '2020-01-05 01:00', '2020-01-01 01:00', '2020-01-01 23:00', '2019-12-31 23:00 +00:00', '2020-01-01 01:00 +00:00');\nGO\n"
        + $"CREATE PROCEDURE dbo.P AS BEGIN\nSELECT I, {expression} AS V FROM dbo.T ORDER BY I;\nEND\nGO\n";
}
