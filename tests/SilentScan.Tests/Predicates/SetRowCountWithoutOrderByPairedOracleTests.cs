using SilentScan.Core.Predicates;
using SilentScan.Tests.Support;

namespace SilentScan.Tests.Predicates;

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.ControlFlowRiskSetRowCountWithoutOrderByRuleId)]
public sealed class SetRowCountWithoutOrderByPairedOracleTests : RuleOracle
{
    private const string Select = "select-under-a-row-limit";

    private const string Statement = "EXEC dbo.P;";

    protected override IReadOnlyList<Func<IFinding, IFinding>> ClaimMutations { get; } =
    [
        finding => ((ControlFlowRiskFinding)finding) with { SourcePath = "dbo.Other" },
        finding => ((ControlFlowRiskFinding)finding) with { RewritableFragmentText = "PRINT 'never written';" },
    ];

    protected override IReadOnlyList<OracleCase> FiringCases { get; } =
    [
        new(Select, Module("SELECT I FROM dbo.R;"), Statement),
    ];

    protected override IReadOnlyList<SilentCase> SilentCases { get; } =
    [
        Silent("order-by-given", "SELECT I FROM dbo.R WHERE I < 3 ORDER BY I;"),
        Silent("aggregate-returns-one-row", "SELECT COUNT(*) AS C FROM dbo.R;"),
        Silent("unique-key-pins-the-row", "SELECT I FROM dbo.R WHERE I = 2;"),
        Silent("limit-reset-before-the-select", "SET ROWCOUNT 0;\nSELECT I FROM dbo.R;"),
    ];

    private static SilentCase Silent(string name, string body) => new(new(name, Module(body), Statement), Select, OwnSetup: true);

    private static string Module(string body) =>
        "CREATE TABLE dbo.R (I INT NOT NULL PRIMARY KEY);\nGO\nINSERT INTO dbo.R (I) VALUES (1), (2), (3);\nGO\n"
        + $"CREATE PROCEDURE dbo.P AS BEGIN\nSET ROWCOUNT 2;\n{body}\nEND\nGO\n";
}
