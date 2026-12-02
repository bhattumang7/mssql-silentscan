using SilentScan.Core.Predicates;
using SilentScan.Tests.Support;

namespace SilentScan.Tests.Predicates;

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.ControlFlowRiskIntegerRadiansDegreesRuleId)]
public sealed class IntegerRadiansDegreesPairedOracleTests : RuleOracle
{
    private const string RadiansOfInteger = "radians-of-an-integer-column";

    private const string Statement = "EXEC dbo.P;";

    protected override IReadOnlyList<Func<IFinding, IFinding>> ClaimMutations { get; } =
    [
        finding => ((ControlFlowRiskFinding)finding) with { SourcePath = "dbo.Other" },
        finding => ((ControlFlowRiskFinding)finding) with { RewritableFragmentText = "RADIANS(Never)" },
    ];

    protected override IReadOnlyList<OracleCase> FiringCases { get; } =
    [
        new(RadiansOfInteger, Module("RADIANS(N)"), Statement),
        new("degrees-of-an-integer-column", Module("DEGREES(N)"), Statement),
        new("radians-of-an-integer-literal", Module("RADIANS(180)"), Statement),
    ];

    protected override IReadOnlyList<SilentCase> SilentCases { get; } =
    [
        new(new("radians-of-a-float-column", Module("RADIANS(F)"), Statement), RadiansOfInteger, OwnSetup: true),
    ];

    private static string Module(string expression) =>
        "CREATE TABLE dbo.T (I INT NOT NULL, N INT NOT NULL, F FLOAT NOT NULL);\nGO\n"
        + "INSERT INTO dbo.T (I, N, F) VALUES (1, 180, 180), (2, 1, 1);\nGO\n"
        + $"CREATE PROCEDURE dbo.P AS BEGIN\nSELECT I, {expression} AS V FROM dbo.T ORDER BY I;\nEND\nGO\n";
}
