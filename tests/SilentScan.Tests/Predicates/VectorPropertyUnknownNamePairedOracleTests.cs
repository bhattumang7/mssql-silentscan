using SilentScan.Core.Predicates;
using SilentScan.Tests.Support;

namespace SilentScan.Tests.Predicates;

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.ControlFlowRiskVectorPropertyUnknownNameRuleId)]
public sealed class VectorPropertyUnknownNamePairedOracleTests : RuleOracle
{
    private const string Fired = "unknown-property";

    private const string Statement = "EXEC dbo.P;";

    protected override IReadOnlyList<Func<IFinding, IFinding>> ClaimMutations { get; } =
    [
        finding => ((ControlFlowRiskFinding)finding) with { SourcePath = "dbo.Other" },
        finding => ((ControlFlowRiskFinding)finding) with { RewritableFragmentText = "NEVER" },
    ];

    protected override IReadOnlyList<OracleCase> FiringCases { get; } =
    [
        new(Fired, Module("VECTORPROPERTY(@v, 'Dimension')"), Statement),
    ];

    protected override IReadOnlyList<SilentCase> SilentCases { get; } =
    [
        new(new("known-property", Module("VECTORPROPERTY(@v, 'Dimensions')"), Statement), Fired, OwnSetup: true),
    ];

    private static string Module(string expression) =>
        $"CREATE PROCEDURE dbo.P AS BEGIN\nDECLARE @v VECTOR(3) = '[1,2,3]';\nSELECT {expression} AS V;\nEND\nGO\n";
}
