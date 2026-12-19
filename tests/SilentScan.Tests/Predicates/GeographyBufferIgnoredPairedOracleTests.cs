using SilentScan.Core.Predicates;
using SilentScan.Tests.Support;

namespace SilentScan.Tests.Predicates;

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.ControlFlowRiskGeographyBufferIgnoredRuleId)]
public sealed class GeographyBufferIgnoredPairedOracleTests : RuleOracle
{
    private const string Fired = "tiny-literal-buffer";

    private const string Statement = "EXEC dbo.P;";

    protected override IReadOnlyList<Func<IFinding, IFinding>> ClaimMutations { get; } =
    [
        finding => ((ControlFlowRiskFinding)finding) with { SourcePath = "dbo.Other" },
        finding => ((ControlFlowRiskFinding)finding) with { RewritableFragmentText = "NEVER" },
    ];

    protected override IReadOnlyList<OracleCase> FiringCases { get; } =
    [
        new(Fired, Module("SELECT geography::Point(47, -122, 4326).STBuffer(0.005).STGeometryType() AS V;"), Statement),
    ];

    protected override IReadOnlyList<SilentCase> SilentCases { get; } =
    [
        new(new("buffer-above-tolerance", Module("SELECT geography::Point(47, -122, 4326).STBuffer(1).STGeometryType() AS V;"), Statement), Fired, OwnSetup: true),
    ];

    private static string Module(string statement) =>
        "CREATE PROCEDURE dbo.P AS BEGIN\n" + statement + "\nEND\nGO\n";
}
