using SilentScan.Core.Predicates;
using SilentScan.Tests.Support;

namespace SilentScan.Tests.Predicates;

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.ControlFlowRiskIntegerAverageConvertedToFractionRuleId)]
public sealed class IntegerAverageConvertedToFractionPairedOracleTests : RuleOracle
{
    private const string ToDecimal = "integer-average-cast-to-decimal-with-scale";

    private const string Statement = "EXEC dbo.P;";

    protected override IReadOnlyList<Func<IFinding, IFinding>> ClaimMutations { get; } =
    [
        finding => ((ControlFlowRiskFinding)finding) with { SourcePath = "dbo.Other" },
        finding => ((ControlFlowRiskFinding)finding) with { RewritableFragmentText = "Never" },
    ];

    protected override IReadOnlyList<OracleCase> FiringCases { get; } =
    [
        new(ToDecimal, Module("SELECT CAST(AVG(i) AS DECIMAL(10, 2)) AS V FROM dbo.T"), Statement),
        new("integer-average-converted-to-float", Module("SELECT CAST(AVG(bi) AS FLOAT) AS V FROM dbo.T"), Statement),
        new("smallint-average-converted-to-money", Module("SELECT CONVERT(MONEY, AVG(si)) AS V FROM dbo.T"), Statement),
        new("distinct-integer-average-converted", Module("SELECT CAST(AVG(DISTINCT i) AS DECIMAL(10, 2)) AS V FROM dbo.T"), Statement),
        new("integer-average-times-a-fraction", Module("SELECT AVG(i) * 1.0 AS V FROM dbo.T"), Statement),
        new("integer-average-assigned-to-a-decimal-variable", Module("DECLARE @a DECIMAL(10, 2); SELECT @a = AVG(i) FROM dbo.T; SELECT @a AS V"), Statement),
    ];

    protected override IReadOnlyList<SilentCase> SilentCases { get; } =
    [
        new(new("decimal-average-cast-to-decimal", Module("SELECT CAST(AVG(d) AS DECIMAL(10, 2)) AS V FROM dbo.T"), Statement), ToDecimal, OwnSetup: true),
        new(new("values-converted-before-averaging", Module("SELECT AVG(CAST(i AS DECIMAL(18, 6))) AS V FROM dbo.T"), Statement), ToDecimal, OwnSetup: true),
        new(new("integer-average-times-an-integer", Module("SELECT AVG(i) * 100 AS V FROM dbo.T"), Statement), ToDecimal, OwnSetup: true),
        new(new("integer-average-cast-to-integer", Module("SELECT CAST(AVG(i) AS INT) AS V FROM dbo.T"), Statement), ToDecimal, OwnSetup: true),
    ];

    private static string Module(string query) =>
        "CREATE TABLE dbo.T (si SMALLINT NOT NULL, i INT NOT NULL, bi BIGINT NOT NULL, d DECIMAL(10, 2) NOT NULL);\nGO\n"
        + "INSERT INTO dbo.T (si, i, bi, d) VALUES (1, 1, 1, 1), (2, 2, 2, 2), (2, 2, 2, 2);\nGO\n"
        + $"CREATE PROCEDURE dbo.P AS BEGIN\n{query};\nEND\nGO\n";
}
