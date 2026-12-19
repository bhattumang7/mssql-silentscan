using SilentScan.Core.Predicates;
using SilentScan.Tests.Support;

namespace SilentScan.Tests.Predicates;

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.WriteLossProductScaleRuleId)]
public sealed class WriteLossProductScalePairedOracleTests : RuleOracle
{
    private const string Firing = "decimal-scale-above-six-multiplied";

    protected override IReadOnlyList<Func<IFinding, IFinding>> ClaimMutations { get; } =
    [
        finding => ((WriteLossFinding)finding) with { ColumnName = "@other" },
        finding => ((WriteLossFinding)finding) with { SourcePath = "dbo.Other" },
    ];

    protected override IReadOnlyList<OracleCase> FiringCases { get; } =
    [
        new(Firing, Module("DECIMAL(12,8)", "0.00000012), (100"), "EXEC dbo.P;"),
    ];

    protected override IReadOnlyList<SilentCase> SilentCases { get; } =
    [
        new(new("decimal-scale-six-or-less-multiplied", Module("DECIMAL(12,6)", "0.000012), (100"), "EXEC dbo.P;"), Firing, OwnSetup: true),
    ];

    private static string Module(string type, string values) =>
        $"CREATE TABLE dbo.T (V {type} NOT NULL);\nINSERT INTO dbo.T VALUES ({values});\nGO\nCREATE PROCEDURE dbo.P AS BEGIN SELECT PRODUCT(V) AS R FROM dbo.T; END\nGO\n";
}
