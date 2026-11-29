using SilentScan.Core.Predicates;
using SilentScan.Tests.Support;

namespace SilentScan.Tests.Predicates;

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.QueryAntiPatternChecksumComparisonRuleId)]
public sealed class ChecksumComparisonPairedOracleTests : RuleOracle
{
    private const string Firing = "checksums-compared-alone";

    protected override IReadOnlyList<Func<IFinding, IFinding>> ClaimMutations { get; } =
    [
        finding => ((QueryAntiPatternFinding)finding) with { SourcePath = "dbo.Other" },
    ];

    protected override IReadOnlyList<OracleCase> FiringCases { get; } =
    [
        new(Firing, Module("CHECKSUM(@a) = CHECKSUM(@b)"), "EXEC dbo.P;"),
    ];

    protected override IReadOnlyList<SilentCase> SilentCases { get; } =
    [
        new(new("checksums-confirmed-by-comparing-the-values", Module("CHECKSUM(@a) = CHECKSUM(@b) AND @a = @b"), "EXEC dbo.P;"), Firing, OwnSetup: true),
    ];

    private static string Module(string condition) =>
        $"CREATE PROCEDURE dbo.P AS BEGIN DECLARE @a NVARCHAR(20) = N'a-b', @b NVARCHAR(20) = N'ab'; IF {condition} SELECT 1 AS V ELSE SELECT 0 AS V; END\nGO\n";
}
