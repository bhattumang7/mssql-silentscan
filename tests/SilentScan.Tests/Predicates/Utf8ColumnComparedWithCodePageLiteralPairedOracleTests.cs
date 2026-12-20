using SilentScan.Core.Predicates;
using SilentScan.Tests.Support;

namespace SilentScan.Tests.Predicates;

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.ControlFlowRiskUtf8ColumnComparedWithCodePageLiteralRuleId)]
public sealed class Utf8ColumnComparedWithCodePageLiteralPairedOracleTests : RuleOracle
{
    private const string Fired = "non-ascii-literal-against-utf8-column";

    private const string Statement = "EXEC dbo.P;";

    protected override IReadOnlyList<Func<IFinding, IFinding>> ClaimMutations { get; } =
    [
        finding => ((ControlFlowRiskFinding)finding) with { SourcePath = "dbo.Other" },
        finding => ((ControlFlowRiskFinding)finding) with { RewritableFragmentText = "NEVER" },
    ];

    protected override IReadOnlyList<OracleCase> FiringCases { get; } =
    [
        new(Fired, Module("SELECT U FROM dbo.T WHERE U = 'caf\u00e9';"), Statement),
        new("in-list-literal", Module("SELECT U FROM dbo.T WHERE U IN ('caf\u00e9', 'zz');"), Statement, Fired),
        new("unequal-literal", Module("SELECT U FROM dbo.T WHERE U <> 'caf\u00e9';"), Statement, Fired),
        new("like-suffix-literal", Module("SELECT U FROM dbo.T WHERE U LIKE '%\u00e9';"), Statement, Fired),
        new("charindex-literal", Module("SELECT CHARINDEX('\u00e9', U) AS P FROM dbo.T;"), Statement, Fired),
    ];

    protected override IReadOnlyList<SilentCase> SilentCases { get; } =
    [
        new(new("ascii-literal-against-utf8-column", Module("SELECT U FROM dbo.T WHERE U = 'cafe';"), Statement), Fired, OwnSetup: true),
    ];

    private static string Module(string statement) =>
        "CREATE TABLE dbo.T (U VARCHAR(20) COLLATE Latin1_General_100_CI_AS_SC_UTF8 NOT NULL, L VARCHAR(20) NOT NULL);\nGO\nINSERT INTO dbo.T (U, L) VALUES (N'caf\u00e9', N'caf\u00e9'), (N'zz', N'zz');\nGO\nCREATE PROCEDURE dbo.P AS BEGIN\n" + statement + "\nEND\nGO\n";
}
