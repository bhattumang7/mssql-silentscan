using SilentScan.Core.Predicates;
using SilentScan.Tests.Support;

namespace SilentScan.Tests.Predicates;

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.ControlFlowRiskMoneyMultiplicationRoundedRuleId)]
public sealed class MoneyMultiplicationRoundedPairedOracleTests : RuleOracle
{
    private const string Statement = "EXEC dbo.P;";

    protected override IReadOnlyList<Func<IFinding, IFinding>> ClaimMutations { get; } =
    [
        finding => ((ControlFlowRiskFinding)finding) with { SourcePath = "dbo.Other" },
        finding => ((ControlFlowRiskFinding)finding) with { RewritableFragmentText = "NeverWritten()" },
    ];

    protected override IReadOnlyList<OracleCase> FiringCases { get; } =
    [
        new("money-times-money", Module("P * R"), Statement),
        new("money-times-smallmoney", Module("P * S"), Statement),
        new("money-variables", "CREATE PROCEDURE dbo.P AS BEGIN DECLARE @m MONEY = 1.2345; SELECT @m * @m AS V; END\nGO\n", Statement),
    ];

    protected override IReadOnlyList<SilentCase> SilentCases { get; } =
    [
        new(new("money-times-int", Module("P * I"), Statement), "money-times-money", OwnSetup: true),
        new(new("money-times-decimal", Module("P * D"), Statement), "money-times-money", OwnSetup: true),
        new(new("converted-before-multiplying", Module("CAST(P AS DECIMAL(19,4)) * R"), Statement), "money-times-money", OwnSetup: true),
    ];

    private static string Module(string expression) =>
        "CREATE TABLE dbo.T (I INT NOT NULL, P MONEY NOT NULL, R MONEY NOT NULL, S SMALLMONEY NOT NULL, D DECIMAL(19,4) NOT NULL);\nGO\nINSERT INTO dbo.T (I, P, R, S, D) VALUES (1, 19.99, 1.0875, 1.0875, 1.0875);\nGO\n"
        + $"CREATE PROCEDURE dbo.P AS BEGIN\nSELECT I, {expression} AS V FROM dbo.T ORDER BY I;\nEND\nGO\n";
}
