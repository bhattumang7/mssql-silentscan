using SilentScan.Core.Predicates;
using SilentScan.Tests.Support;

namespace SilentScan.Tests.Predicates;

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.ControlFlowRiskDateBucketOffsetBucketsInUtcRuleId)]
public sealed class DateBucketOffsetBucketsInUtcPairedOracleTests : RuleOracle
{
    private const string Fired = "day-bucket-of-datetimeoffset";

    private const string Statement = "EXEC dbo.P;";

    protected override IReadOnlyList<Func<IFinding, IFinding>> ClaimMutations { get; } =
    [
        finding => ((ControlFlowRiskFinding)finding) with { SourcePath = "dbo.Other" },
        finding => ((ControlFlowRiskFinding)finding) with { RewritableFragmentText = "NEVER" },
    ];

    protected override IReadOnlyList<OracleCase> FiringCases { get; } =
    [
        new(Fired, Module("DECLARE @d datetimeoffset = '2026-03-01 01:00 +05:00';\nSELECT DATE_BUCKET(day, 1, @d) AS V;"), Statement),
    ];

    protected override IReadOnlyList<SilentCase> SilentCases { get; } =
    [
        new(new("day-bucket-of-datetime2", Module("DECLARE @d datetime2 = '2026-03-01 01:00';\nSELECT DATE_BUCKET(day, 1, @d) AS V;"), Statement), Fired, OwnSetup: true),
    ];

    private static string Module(string statement) =>
        "CREATE PROCEDURE dbo.P AS BEGIN\n" + statement + "\nEND\nGO\n";
}
