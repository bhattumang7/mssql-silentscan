using SilentScan.Core.Predicates;
using SilentScan.Tests.Support;

namespace SilentScan.Tests.Predicates;

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.WriteLossPercentileContRoundingRuleId)]
public sealed class WriteLossPercentileContRoundingPairedOracleTests : RuleOracle
{
    private const string Firing = "bigint-ordered-by-percentile-cont";

    protected override IReadOnlyList<Func<IFinding, IFinding>> ClaimMutations { get; } =
    [
        finding => ((WriteLossFinding)finding) with { ColumnName = "@other" },
        finding => ((WriteLossFinding)finding) with { SourcePath = "dbo.Other" },
    ];

    protected override IReadOnlyList<OracleCase> FiringCases { get; } =
    [
        new(Firing, Module("BIGINT", "9007199254740993", "PERCENTILE_CONT"), "EXEC dbo.P;"),
        new("bigint-ordered-by-approx-percentile-cont", "CREATE TABLE dbo.T (V BIGINT NOT NULL);\nINSERT INTO dbo.T VALUES (9007199254740993);\nGO\nCREATE PROCEDURE dbo.P AS BEGIN SELECT APPROX_PERCENTILE_CONT(0.5) WITHIN GROUP (ORDER BY V) AS R FROM dbo.T; END\nGO\n", "EXEC dbo.P;", Firing),
        new("bigint-expression-ordered-by-percentile-cont", "CREATE TABLE dbo.T (V BIGINT NOT NULL);\nINSERT INTO dbo.T VALUES (9007199254740993);\nGO\nCREATE PROCEDURE dbo.P AS BEGIN SELECT DISTINCT PERCENTILE_CONT(0.5) WITHIN GROUP (ORDER BY V + 0) OVER () AS R FROM dbo.T; END\nGO\n", "EXEC dbo.P;", Firing),
        new("wide-decimal-ordered-by-percentile-cont", Module("DECIMAL(20,0)", "90071992547409931", "PERCENTILE_CONT"), "EXEC dbo.P;"),
    ];

    protected override IReadOnlyList<SilentCase> SilentCases { get; } =
    [
        new(new("int-ordered-by-percentile-cont", Module("INT", "2147483647", "PERCENTILE_CONT"), "EXEC dbo.P;"), Firing, OwnSetup: true),
    ];

    private static string Module(string type, string value, string function) =>
        $"CREATE TABLE dbo.T (V {type} NOT NULL);\nINSERT INTO dbo.T VALUES ({value});\nGO\nCREATE PROCEDURE dbo.P AS BEGIN SELECT DISTINCT {function}(0.5) WITHIN GROUP (ORDER BY V) OVER () AS R FROM dbo.T; END\nGO\n";
}
