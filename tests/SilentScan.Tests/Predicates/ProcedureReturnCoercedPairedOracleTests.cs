using SilentScan.Core.Predicates;
using SilentScan.Tests.Support;

namespace SilentScan.Tests.Predicates;

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.ControlFlowRiskProcedureReturnCoercedRuleId)]
public sealed class ProcedureReturnCoercedPairedOracleTests : RuleOracle
{
    private const string ReturnNull = "return-null-in-procedure";
    private const string ReturnFractional = "return-fractional-in-procedure";

    private const string Statement = "EXEC dbo.Caller;";

    protected override IReadOnlyList<Func<IFinding, IFinding>> ClaimMutations { get; } =
    [
        finding => ((ControlFlowRiskFinding)finding) with { SourcePath = "dbo.Other" },
        finding => ((ControlFlowRiskFinding)finding) with { RewritableFragmentText = "RETURN 0" },
    ];

    protected override IReadOnlyList<OracleCase> FiringCases { get; } =
    [
        new(ReturnNull, ProcWithCaller("RETURN NULL;"), Statement),
        new(ReturnFractional, ProcWithCaller("RETURN 1.9;"), Statement),
    ];

    protected override IReadOnlyList<SilentCase> SilentCases { get; } =
    [
        new(new("return-integer-in-procedure", ProcWithCaller("RETURN 1;"), Statement), ReturnNull, OwnSetup: true),
        new(new("output-parameter-preserves-value",
            "CREATE PROCEDURE dbo.P (@Out DECIMAL(10, 2) OUTPUT) AS BEGIN SET @Out = 1.9; RETURN 0; END\nGO\n"
            + "CREATE PROCEDURE dbo.Caller AS BEGIN DECLARE @out DECIMAL(10, 2); EXEC dbo.P @Out = @out OUTPUT; SELECT @out AS R; END\nGO\n",
            Statement), ReturnFractional, OwnSetup: true),
        WholeLiteral("return-whole-real-literal-in-procedure", "RETURN 2e0;"),
        WholeLiteral("return-whole-money-literal-in-procedure", "RETURN $2.00;"),
    ];

    private static SilentCase WholeLiteral(string name, string body) =>
        new(new(name, ProcWithCaller(body), Statement), ReturnFractional,
            finding => ((ControlFlowRiskFinding)finding) with { RewritableFragmentText = body, ReplacementFragmentText = "RETURN 2" },
            OwnSetup: true);

    private static string ProcWithCaller(string body) =>
        $"CREATE PROCEDURE dbo.P AS BEGIN\n{body}\nEND\nGO\n"
        + "CREATE PROCEDURE dbo.Caller AS BEGIN DECLARE @rc INT; EXEC @rc = dbo.P; SELECT @rc AS R; END\nGO\n";
}
