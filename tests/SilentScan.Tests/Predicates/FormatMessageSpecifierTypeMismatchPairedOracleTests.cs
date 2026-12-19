using SilentScan.Core.Predicates;
using SilentScan.Tests.Support;

namespace SilentScan.Tests.Predicates;

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.ControlFlowRiskFormatMessageSpecifierTypeMismatchRuleId)]
public sealed class FormatMessageSpecifierTypeMismatchPairedOracleTests : RuleOracle
{
    private const string Fired = "specifier-does-not-match-argument";

    private const string Statement = "EXEC dbo.P;";

    protected override IReadOnlyList<Func<IFinding, IFinding>> ClaimMutations { get; } =
    [
        finding => ((ControlFlowRiskFinding)finding) with { SourcePath = "dbo.Other" },
        finding => ((ControlFlowRiskFinding)finding) with { RewritableFragmentText = "NEVER" },
    ];

    protected override IReadOnlyList<OracleCase> FiringCases { get; } =
    [
        new(Fired, Module("DECLARE @n bigint = 5;\nSELECT FORMATMESSAGE('id %d', @n) AS V;"), Statement),
        new("int-with-string-specifier", Module("DECLARE @n int = 5;\nSELECT FORMATMESSAGE('id %s', @n) AS V;"), Statement, Fired),
    ];

    protected override IReadOnlyList<SilentCase> SilentCases { get; } =
    [
        new(new("specifier-matches-argument", Module("DECLARE @n bigint = 5;\nSELECT FORMATMESSAGE('id %I64d', @n) AS V;"), Statement), Fired, OwnSetup: true),
    ];

    private static string Module(string statement) =>
        "CREATE PROCEDURE dbo.P AS BEGIN\n" + statement + "\nEND\nGO\n";
}
