using SilentScan.Core.Predicates;
using SilentScan.Tests.Support;

namespace SilentScan.Tests.Predicates;

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.ControlFlowRiskChooseNondeterministicIndexRuleId)]
public sealed class ChooseNondeterministicIndexPairedOracleTests : RuleOracle
{
    private const string NewIdIndex = "choose-with-newid-index";

    private const string Statement = "EXEC dbo.P;";

    protected override IReadOnlyList<Func<IFinding, IFinding>> ClaimMutations { get; } =
    [
        finding => ((ControlFlowRiskFinding)finding) with { SourcePath = "dbo.Other" },
        finding => ((ControlFlowRiskFinding)finding) with { RewritableFragmentText = "CHOOSE(7, 'a', 'b', 'c')" },
    ];

    protected override IReadOnlyList<OracleCase> FiringCases { get; } =
    [
        new(NewIdIndex, Module("CHOOSE(ABS(CHECKSUM(NEWID())) % 3 + 1, 'a', 'b', 'c')"), Statement),
        new("choose-with-crypt-gen-random-index", Module("CHOOSE(ABS(CAST(CRYPT_GEN_RANDOM(4) AS INT)) % 3 + 1, 'a', 'b', 'c')"), Statement),
    ];

    protected override IReadOnlyList<SilentCase> SilentCases { get; } =
    [
        new(new("choose-with-a-deterministic-index", Module("CHOOSE(I % 3 + 1, 'a', 'b', 'c')"), Statement), NewIdIndex, OwnSetup: true),
        new(new("choose-with-a-materialised-column-index", MaterialisedModule(), Statement), NewIdIndex, OwnSetup: true),
    ];

    private static string Module(string expression) =>
        Table() + $"CREATE PROCEDURE dbo.P AS BEGIN\nSELECT {expression} AS V FROM dbo.T;\nEND\nGO\n";

    private static string MaterialisedModule() =>
        Table() + "CREATE PROCEDURE dbo.P AS BEGIN\nSELECT CHOOSE(q.K, 'a', 'b', 'c') AS V FROM (SELECT I % 3 + 1 AS K FROM dbo.T) AS q;\nEND\nGO\n";

    private static string Table() =>
        "CREATE TABLE dbo.T (I INT NOT NULL);\nGO\n"
        + "INSERT INTO dbo.T (I) SELECT TOP (3000) ROW_NUMBER() OVER (ORDER BY (SELECT 1)) FROM sys.all_columns;\nGO\n";
}
