using SilentScan.Core.Predicates;
using SilentScan.Tests.Support;

namespace SilentScan.Tests.Predicates;

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.ControlFlowRiskFormatMessageCutsLongFormatRuleId)]
public sealed class FormatMessageCutsLongFormatPairedOracleTests : RuleOracle
{
    private const string Fired = "max-format-string";

    private const string Statement = "EXEC dbo.P;";

    protected override IReadOnlyList<Func<IFinding, IFinding>> ClaimMutations { get; } =
    [
        finding => ((ControlFlowRiskFinding)finding) with { SourcePath = "dbo.Other" },
        finding => ((ControlFlowRiskFinding)finding) with { RewritableFragmentText = "NEVER" },
    ];

    protected override IReadOnlyList<OracleCase> FiringCases { get; } =
    [
        new(Fired, Module("DECLARE @m NVARCHAR(MAX) = REPLICATE(CAST('a' AS NVARCHAR(MAX)), 3000);\nSELECT FORMATMESSAGE(@m) AS V;"), Statement),
        new("long-declared-format-string", Module("DECLARE @m NVARCHAR(4000) = REPLICATE(N'a', 3000);\nSELECT FORMATMESSAGE(@m) AS V;"), Statement),
        new("long-literal-format-string", Module("SELECT FORMATMESSAGE('" + new string('a', 2100) + "') AS V;"), Statement),
    ];

    protected override IReadOnlyList<SilentCase> SilentCases { get; } =
    [
        new(new("bounded-format-string", Module("DECLARE @m NVARCHAR(200) = REPLICATE('a', 100);\nSELECT FORMATMESSAGE(@m) AS V;"), Statement), Fired, OwnSetup: true),
    ];

    private static string Module(string statement) =>
        "CREATE PROCEDURE dbo.P AS BEGIN\n" + statement + "\nEND\nGO\n";
}
