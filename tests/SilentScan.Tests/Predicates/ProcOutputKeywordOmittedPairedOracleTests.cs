using SilentScan.Core.Predicates;
using SilentScan.Tests.Support;

namespace SilentScan.Tests.Predicates;

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.ControlFlowRiskProcOutputKeywordOmittedRuleId)]
public sealed class ProcOutputKeywordOmittedPairedOracleTests : RuleOracle
{
    private const string Positional = "output-parameter-passed-without-output";

    private const string Statement = "EXEC dbo.P;";

    protected override IReadOnlyList<Func<IFinding, IFinding>> ClaimMutations { get; } =
    [
        finding => ((ControlFlowRiskFinding)finding) with { SourcePath = "dbo.Other" },
        finding => ((ControlFlowRiskFinding)finding) with { RewritableFragmentText = "NeverWritten()" },
    ];

    protected override IReadOnlyList<OracleCase> FiringCases { get; } =
    [
        new(Positional, Module("EXEC dbo.Callee @v;"), Statement),
        new("output-parameter-passed-by-name-without-output", Module("EXEC dbo.Callee @o = @v;"), Statement),
    ];

    protected override IReadOnlyList<SilentCase> SilentCases { get; } =
    [
        new(new("output-keyword-given", Module("EXEC dbo.Callee @d OUTPUT;"), Statement), Positional, OwnSetup: true),
        new(new("input-parameter", Module("EXEC dbo.Callee @v;", "@o INT, @i INT = 0"), Statement), Positional, OwnSetup: true),
    ];

    private static string Module(string call, string parameters = "@o INT OUTPUT, @i INT = 0") =>
        $"CREATE PROCEDURE dbo.Callee {parameters} AS SET @o = 42;\nGO\n"
        + $"CREATE PROCEDURE dbo.P AS BEGIN\nDECLARE @v INT = 1, @d INT = 0;\nBEGIN TRY\n{call}\nEND TRY\nBEGIN CATCH\nEND CATCH\nSELECT @v AS V;\nEND\nGO\n";
}
