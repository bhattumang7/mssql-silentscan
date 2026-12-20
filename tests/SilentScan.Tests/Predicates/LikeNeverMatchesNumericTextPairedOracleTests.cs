using SilentScan.Core.Predicates;
using SilentScan.Tests.Support;

namespace SilentScan.Tests.Predicates;

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.ControlFlowRiskLikeNeverMatchesNumericTextRuleId)]
public sealed class LikeNeverMatchesNumericTextPairedOracleTests : RuleOracle
{
    private const string Fired = "money-pattern-ending-in-three-digits";

    private const string Statement = "EXEC dbo.P;";

    protected override IReadOnlyList<Func<IFinding, IFinding>> ClaimMutations { get; } =
    [
        finding => ((ControlFlowRiskFinding)finding) with { SourcePath = "dbo.Other" },
        finding => ((ControlFlowRiskFinding)finding) with { RewritableFragmentText = "NEVER" },
    ];

    protected override IReadOnlyList<OracleCase> FiringCases { get; } =
    [
        new(Fired, Module("MONEY", "1234.5678", "%5678"), Statement),
        new("money-pattern-with-three-decimals", Module("SMALLMONEY", "1234.5678", "%.567%"), Statement),
        new("float-pattern-with-seven-digits", Module("FLOAT", "1234567", "1234567%"), Statement),
    ];

    protected override IReadOnlyList<SilentCase> SilentCases { get; } =
    [
        new(new("pattern-the-text-can-hold", Module("MONEY", "1234.5678", "%4.57"), Statement), Fired, OwnSetup: true),
    ];

    private static string Module(string type, string value, string pattern) =>
        $"CREATE TABLE dbo.T (Id INT NOT NULL, V {type} NOT NULL);\nINSERT INTO dbo.T VALUES (1, {value});\nGO\nCREATE PROCEDURE dbo.P AS BEGIN\nSELECT Id FROM dbo.T WHERE V LIKE '{pattern}';\nEND\nGO\n";
}
