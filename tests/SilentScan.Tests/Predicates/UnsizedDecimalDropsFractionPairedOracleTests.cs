using SilentScan.Core.Predicates;
using SilentScan.Tests.Support;

namespace SilentScan.Tests.Predicates;

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.ControlFlowRiskUnsizedDecimalDropsFractionRuleId)]
public sealed class UnsizedDecimalDropsFractionPairedOracleTests : RuleOracle
{
    private const string Fired = "cast-of-a-scaled-decimal-to-unsized-decimal";

    private const string Statement = "EXEC dbo.P;";

    protected override IReadOnlyList<Func<IFinding, IFinding>> ClaimMutations { get; } =
    [
        finding => ((ControlFlowRiskFinding)finding) with { SourcePath = "dbo.Other" },
        finding => ((ControlFlowRiskFinding)finding) with { RewritableFragmentText = "CAST(Never AS DECIMAL)" },
    ];

    protected override IReadOnlyList<OracleCase> FiringCases { get; } =
    [
        new(Fired, Module("CAST(V AS DECIMAL)", "DECIMAL(10, 2)", "12.50"), Statement),
        new("convert-of-money-to-unsized-numeric", Module("CONVERT(NUMERIC, V)", "MONEY", "12.50"), Statement),
    ];

    protected override IReadOnlyList<SilentCase> SilentCases { get; } =
    [
        new(new("cast-of-an-integer-to-unsized-decimal", Module("CAST(V AS DECIMAL)", "INT", "12"), Statement), Fired, OwnSetup: true),
        new(new("cast-of-a-scaled-decimal-to-sized-decimal", Module("CAST(V AS DECIMAL(10, 2))", "DECIMAL(10, 2)", "12.50"), Statement), Fired, OwnSetup: true),
    ];

    private static string Module(string expression, string type, string value) =>
        $"CREATE TABLE dbo.T (V {type} NOT NULL);\nGO\nINSERT INTO dbo.T (V) VALUES ({value});\nGO\n"
        + $"CREATE PROCEDURE dbo.P AS BEGIN\nSELECT {expression} AS R FROM dbo.T;\nEND\nGO\n";
}
