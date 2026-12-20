using SilentScan.Core.Predicates;
using SilentScan.Tests.Support;

namespace SilentScan.Tests.Predicates;

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.ControlFlowRiskJsonModifyNativeNullPathRuleId)]
public sealed class JsonModifyNativeNullPathPairedOracleTests : RuleOracle
{
    private const string Statement = "EXEC dbo.P;";

    protected override IReadOnlyList<Func<IFinding, IFinding>> ClaimMutations { get; } =
    [
        finding => ((ControlFlowRiskFinding)finding) with { SourcePath = "dbo.Other" },
        finding => ((ControlFlowRiskFinding)finding) with { RewritableFragmentText = "NeverWritten()" },
    ];

    protected override IReadOnlyList<OracleCase> FiringCases { get; } =
    [
        new("native-json-null-path", Module("SELECT JSON_MODIFY(CAST('{\"a\":1}' AS JSON), CAST(NULL AS NVARCHAR(20)), 2) AS V;"), Statement),
        new("native-json-column-null-path", "CREATE TABLE dbo.T (D JSON NOT NULL);\nINSERT INTO dbo.T VALUES ('{\"a\":1}');\nGO\n" + Module("SELECT JSON_MODIFY(D, CAST(NULL AS NVARCHAR(20)), 2) AS V FROM dbo.T;"), Statement, "native-json-null-path"),
    ];

    protected override IReadOnlyList<SilentCase> SilentCases { get; } =
    [
        new(new("non-null-path", Module("SELECT JSON_MODIFY(CAST('{\"a\":1}' AS JSON), '$.a', 2) AS V;"), Statement), "native-json-null-path", OwnSetup: true),
    ];

    private static string Module(string body) =>
        $"CREATE PROCEDURE dbo.P AS BEGIN\n{body}\nEND\nGO\n";
}
