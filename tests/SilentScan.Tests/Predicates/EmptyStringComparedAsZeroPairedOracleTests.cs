using SilentScan.Core.Predicates;
using SilentScan.Tests.Support;

namespace SilentScan.Tests.Predicates;

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.ControlFlowRiskEmptyStringComparedAsZeroRuleId)]
public sealed class EmptyStringComparedAsZeroPairedOracleTests : RuleOracle
{
    private const string Statement = "EXEC dbo.P;";

    protected override IReadOnlyList<Func<IFinding, IFinding>> ClaimMutations { get; } =
    [
        finding => ((ControlFlowRiskFinding)finding) with { SourcePath = "dbo.Other" },
        finding => ((ControlFlowRiskFinding)finding) with { RewritableFragmentText = "NeverWritten()" },
    ];

    protected override IReadOnlyList<OracleCase> FiringCases { get; } =
    [
        new("integer-equals-empty-string", Module("N = ''"), Statement),
        new("date-equals-empty-string", Module("D = ''"), Statement),
        new("money-differs-from-empty-string", Module("M <> ''"), Statement),
        new("integer-equals-blank-string", Module("N = '   '"), Statement),
    ];

    protected override IReadOnlyList<SilentCase> SilentCases { get; } =
    [
        new(new("text-equals-empty-string", Module("S = ''"), Statement), "integer-equals-empty-string", OwnSetup: true),
    ];

    private static string Module(string expression) =>
        "CREATE TABLE dbo.T (I INT NOT NULL, N INT NOT NULL, D DATE NOT NULL, M MONEY NOT NULL, S VARCHAR(10) NOT NULL);\nGO\nINSERT INTO dbo.T (I, N, D, M, S) VALUES (1, 0, '19000101', 0, 'a'), (2, 5, '20240101', 5, 'b');\nGO\n"
        + $"CREATE PROCEDURE dbo.P AS BEGIN\nSELECT I FROM dbo.T WHERE {expression} ORDER BY I;\nEND\nGO\n";
}
