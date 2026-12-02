using SilentScan.Core.Predicates;
using SilentScan.Tests.Support;

namespace SilentScan.Tests.Predicates;

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.ControlFlowRiskInsertTopIgnoresOrderByRuleId)]
public sealed class InsertTopIgnoresOrderByPairedOracleTests : RuleOracle
{
    private const string TopOnInsert = "top-on-the-insert-with-order-by";

    private const string Statement = "EXEC dbo.P;";

    protected override IReadOnlyList<Func<IFinding, IFinding>> ClaimMutations { get; } =
    [
        finding => ((ControlFlowRiskFinding)finding) with { SourcePath = "dbo.Other" },
        finding => ((ControlFlowRiskFinding)finding) with { RewritableFragmentText = "INSERT TOP (1) INTO dbo.Never SELECT 1 ORDER BY 1" },
    ];

    protected override IReadOnlyList<OracleCase> FiringCases { get; } =
    [
        new(TopOnInsert, Module("INSERT TOP (3) INTO dbo.Dst (A) SELECT A FROM dbo.Src ORDER BY A DESC"), Statement),
        new("top-on-the-insert-with-a-literal-count", Module("INSERT TOP (5) INTO dbo.Dst (A) SELECT A FROM dbo.Src ORDER BY A DESC"),Statement),
    ];

    protected override IReadOnlyList<SilentCase> SilentCases { get; } =
    [
        new(new("top-in-the-select", Module("INSERT INTO dbo.Dst (A) SELECT TOP (3) A FROM dbo.Src ORDER BY A DESC"), Statement), TopOnInsert, OwnSetup: true),
        new(new("top-on-the-insert-without-order-by", Module("INSERT TOP (3) INTO dbo.Dst (A) SELECT A FROM dbo.Src"), Statement), TopOnInsert, OwnSetup: true),
        new(new("top-on-the-insert-with-values", Module("INSERT TOP (3) INTO dbo.Dst (A) VALUES (1)"), Statement), TopOnInsert, OwnSetup: true),
    ];

    private static string Module(string insert) =>
        "CREATE TABLE dbo.Src (A INT NOT NULL PRIMARY KEY);\nGO\nCREATE TABLE dbo.Dst (A INT NOT NULL);\nGO\n"
        + "INSERT INTO dbo.Src (A) SELECT TOP (200) ROW_NUMBER() OVER (ORDER BY (SELECT 1)) FROM sys.all_columns;\nGO\n"
        + $"CREATE PROCEDURE dbo.P AS BEGIN\n{insert};\nSELECT A FROM dbo.Dst ORDER BY A;\nEND\nGO\n";
}
