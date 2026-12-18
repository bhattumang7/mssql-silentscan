using SilentScan.Core.Predicates;
using SilentScan.Tests.Support;

namespace SilentScan.Tests.Predicates;

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.ControlFlowRiskColumnsUpdatedByteOrderRuleId)]
public sealed class ColumnsUpdatedByteOrderPairedOracleTests : RuleOracle
{
    private const string Wide = "mask-on-a-wide-table";

    private const string Statement = "EXEC dbo.P;";

    protected override IReadOnlyList<Func<IFinding, IFinding>> ClaimMutations { get; } =
    [
        finding => ((ControlFlowRiskFinding)finding) with { SourcePath = "dbo.Other" },
        finding => ((ControlFlowRiskFinding)finding) with { RewritableFragmentText = "NeverWritten()" },
    ];

    protected override IReadOnlyList<OracleCase> FiringCases { get; } =
    [
        new(Wide, Module("a INT, b INT, c INT, d INT, e INT, f INT, g INT, h INT, i INT, j INT", "(COLUMNS_UPDATED() & 1) > 0"), Statement),
    ];

    protected override IReadOnlyList<SilentCase> SilentCases { get; } =
    [
        new(new("table-up-to-eight-columns", Module("a INT, b INT, c INT, d INT, e INT, f INT, g INT, h INT", "(COLUMNS_UPDATED() & 1) > 0"), Statement), Wide, OwnSetup: true),
        new(new("byte-selected-first", Module("a INT, b INT, c INT, d INT, e INT, f INT, g INT, h INT, i INT, j INT", "(CAST(SUBSTRING(COLUMNS_UPDATED(), 1, 1) AS INT) & 1) > 0"), Statement), Wide, OwnSetup: true),
    ];

    private static string Module(string columns, string test) =>
        $"CREATE TABLE dbo.Wide ({columns});\nGO\nINSERT dbo.Wide (a) VALUES (1);\nGO\n"
        + "CREATE TABLE dbo.CuLog (Id INT IDENTITY(1, 1) NOT NULL, V INT NOT NULL);\nGO\n"
        + $"CREATE TRIGGER dbo.TrWide ON dbo.Wide AFTER UPDATE AS BEGIN\nSET NOCOUNT ON;\nINSERT dbo.CuLog (V) SELECT CASE WHEN {test} THEN 1 ELSE 0 END;\nEND\nGO\n"
        + "CREATE PROCEDURE dbo.P AS BEGIN\nUPDATE dbo.Wide SET a = 2;\nSELECT TOP (1) V FROM dbo.CuLog ORDER BY Id DESC;\nEND\nGO\n";
}
