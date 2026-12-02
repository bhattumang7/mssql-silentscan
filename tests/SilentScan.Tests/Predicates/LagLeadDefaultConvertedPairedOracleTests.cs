using SilentScan.Core.Predicates;
using SilentScan.Tests.Support;

namespace SilentScan.Tests.Predicates;

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.ControlFlowRiskLagLeadDefaultConvertedRuleId)]
public sealed class LagLeadDefaultConvertedPairedOracleTests : RuleOracle
{
    private const string IntegerValue = "integer-value-and-fractional-default";

    private const string Statement = "EXEC dbo.P;";

    protected override IReadOnlyList<Func<IFinding, IFinding>> ClaimMutations { get; } =
    [
        finding => ((ControlFlowRiskFinding)finding) with { SourcePath = "dbo.Other" },
        finding => ((ControlFlowRiskFinding)finding) with { RewritableFragmentText = "LAG(Never, 1, 0) OVER (ORDER BY I)" },
        finding => ((ControlFlowRiskFinding)finding) with { FragmentOffsetInModule = 0 },
    ];

    protected override IReadOnlyList<OracleCase> FiringCases { get; } =
    [
        new(IntegerValue, Module("LAG(X, 1, 1.5)"), Statement),
        new("lead-integer-value-and-fractional-default", Module("LEAD(X, 1, 1.5)", "I DESC"), Statement),
        new("decimal-value-and-longer-scale-default", Module("LAG(D, 1, 1.55)"), Statement),
        new("string-value-and-longer-default", Module("LAG(V, 1, 'abcdefghij')"), Statement),
    ];

    protected override IReadOnlyList<SilentCase> SilentCases { get; } =
    [
        new(new("decimal-value-and-fitting-default", Module("LAG(D, 1, 1.5)"), Statement), IntegerValue, OwnSetup: true),
        new(new("integer-value-and-integer-default", Module("LAG(X, 1, 7)"), Statement), IntegerValue, OwnSetup: true),
        new(new("integer-value-and-whole-decimal-default", Module("LAG(X, 1, 2.0)"), Statement), IntegerValue, OwnSetup: true),
        new(new("string-value-and-fitting-default", Module("LAG(V, 1, 'ab')"), Statement), IntegerValue, OwnSetup: true),
        new(new("two-argument-lag", Module("LAG(X, 1)"), Statement), IntegerValue, OwnSetup: true),
    ];

    private static string Module(string call, string order = "I") =>
        "CREATE TABLE dbo.T (I INT NOT NULL, X INT NOT NULL, V VARCHAR(2) NOT NULL, D DECIMAL(5,1) NOT NULL);\nGO\n"
        + "INSERT INTO dbo.T (I, X, V, D) VALUES (1, 5, 'ab', 1.5), (2, 6, 'cd', 2.5);\nGO\n"
        + $"CREATE PROCEDURE dbo.P AS BEGIN\nSELECT I, {call} OVER (ORDER BY {order}) AS R FROM dbo.T ORDER BY I;\nEND\nGO\n";
}
