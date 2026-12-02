using SilentScan.Core.Predicates;
using SilentScan.Tests.Support;

namespace SilentScan.Tests.Predicates;

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.ControlFlowRiskIntegerDivisionConvertedToFractionRuleId)]
public sealed class IntegerDivisionConvertedToFractionPairedOracleTests : RuleOracle
{
    private const string ToDecimal = "integer-quotient-cast-to-decimal-with-scale";

    private const string Statement = "EXEC dbo.P;";

    protected override IReadOnlyList<Func<IFinding, IFinding>> ClaimMutations { get; } =
    [
        finding => ((ControlFlowRiskFinding)finding) with { SourcePath = "dbo.Other" },
        finding => ((ControlFlowRiskFinding)finding) with { RewritableFragmentText = "Never" },
    ];

    protected override IReadOnlyList<OracleCase> FiringCases { get; } =
    [
        new(ToDecimal, Module("SELECT CAST(a / b AS DECIMAL(9, 2)) AS V FROM dbo.T ORDER BY a"), Statement),
        new("integer-quotient-scaled-by-a-decimal-factor", Module("SELECT CAST(a / b * 100.0 AS DECIMAL(9, 2)) AS V FROM dbo.T ORDER BY a"), Statement),
        new("integer-quotient-converted-with-convert", Module("SELECT CONVERT(DECIMAL(9, 2), a / b) AS V FROM dbo.T ORDER BY a"), Statement),
        new("bigint-quotient-cast-to-float", Module("SELECT CAST(bi / b AS FLOAT) AS V FROM dbo.T ORDER BY a"), Statement),
    ];

    protected override IReadOnlyList<SilentCase> SilentCases { get; } =
    [
        new(new("decimal-numerator", Module("SELECT CAST(a * 1.0 / b AS DECIMAL(9, 2)) AS V FROM dbo.T ORDER BY a"), Statement), ToDecimal, OwnSetup: true),
        new(new("decimal-column-numerator", Module("SELECT CAST(d / b AS DECIMAL(9, 2)) AS V FROM dbo.T ORDER BY a"), Statement), ToDecimal, OwnSetup: true),
        new(new("integer-target", Module("SELECT CAST(a / b AS INT) AS V FROM dbo.T ORDER BY a"), Statement), ToDecimal, OwnSetup: true),
        new(new("dividend-widened-first", Module("SELECT CAST(CAST(a AS DECIMAL(38, 6)) / b AS DECIMAL(9, 2)) AS V FROM dbo.T ORDER BY a"), Statement), ToDecimal, OwnSetup: true),
    ];

    private static string Module(string query) =>
        "CREATE TABLE dbo.T (a INT NOT NULL, b INT NOT NULL, bi BIGINT NOT NULL, d DECIMAL(10, 2) NOT NULL);\nGO\n"
        + "INSERT INTO dbo.T (a, b, bi, d) VALUES (7, 2, 7, 7), (1, 3, 1, 1);\nGO\n"
        + $"CREATE PROCEDURE dbo.P AS BEGIN\n{query};\nEND\nGO\n";
}
