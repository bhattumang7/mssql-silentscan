using SilentScan.Core.Predicates;
using SilentScan.Tests.Support;

namespace SilentScan.Tests.Predicates;

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.ControlFlowRiskBranchTypeMergeLossRuleId)]
public sealed class BranchTypeMergeLossPairedOracleTests : RuleOracle
{
    private const string NarrowAndWideDecimal = "case-over-a-narrow-and-a-wide-decimal";

    private const string Statement = "EXEC dbo.P;";

    protected override IReadOnlyList<Func<IFinding, IFinding>> ClaimMutations { get; } =
    [
        finding => ((ControlFlowRiskFinding)finding) with { SourcePath = "dbo.Other" },
        finding => ((ControlFlowRiskFinding)finding) with { RewritableFragmentText = "CASE WHEN K = 9 THEN Never ELSE Never END" },
    ];

    protected override IReadOnlyList<OracleCase> FiringCases { get; } =
    [
        new(NarrowAndWideDecimal, Module("CASE WHEN K = 1 THEN D104 ELSE D380 END"), Statement),
        new("iif-over-a-narrow-and-a-wide-decimal", Module("IIF(K = 1, D104, D380)"), Statement),
        new("coalesce-over-a-long-varchar-and-an-nvarchar", Module("COALESCE(V8000, N50)"), Statement),
        new("least-over-a-narrow-and-a-wide-decimal", Module("LEAST(D104, D380)"), Statement),
        new("greatest-over-a-bigint-and-a-float", Module("GREATEST(Big, F)"), Statement),
        new("case-over-a-bigint-and-a-float", Module("CASE WHEN K = 1 THEN Big ELSE F END"), Statement),
        new("case-over-variables-of-different-decimals", Variables("CASE WHEN 1 = (SELECT MIN(K) FROM dbo.T) THEN @narrow ELSE @wide END"), Statement),
    ];

    protected override IReadOnlyList<SilentCase> SilentCases { get; } =
    [
        new(new("case-over-decimals-that-fit", Module("CASE WHEN K = 1 THEN D104 ELSE D52 END"), Statement), NarrowAndWideDecimal, OwnSetup: true),
        new(new("coalesce-over-a-4000-varchar-and-an-nvarchar", Module("COALESCE(V4000, N50)"), Statement), NarrowAndWideDecimal, OwnSetup: true),
        new(new("least-over-decimals-that-fit", Module("LEAST(D104, D52)"), Statement), NarrowAndWideDecimal, OwnSetup: true),
        new(new("isnull-over-a-long-varchar-and-an-nvarchar", Module("ISNULL(V8000, N50)"), Statement), NarrowAndWideDecimal, OwnSetup: true),
    ];

    private static string Variables(string expression) =>
        "CREATE TABLE dbo.T (K INT NOT NULL);\nGO\nINSERT INTO dbo.T (K) VALUES (1);\nGO\n"
        + $"CREATE PROCEDURE dbo.P AS BEGIN\nDECLARE @narrow DECIMAL(10,4) = 1.2345, @wide DECIMAL(38,0) = 7;\nSELECT {expression} AS V;\nEND\nGO\n";

    private static string Module(string expression) =>
        "CREATE TABLE dbo.T (K INT NOT NULL, D104 DECIMAL(10,4) NOT NULL, D380 DECIMAL(38,0) NOT NULL, D52 DECIMAL(5,2) NOT NULL, V8000 VARCHAR(8000) NULL, V4000 VARCHAR(4000) NULL, N50 NVARCHAR(50) NULL, Big BIGINT NOT NULL, F FLOAT NOT NULL);\nGO\n"
        + "INSERT INTO dbo.T (K, D104, D380, D52, V8000, V4000, N50, Big, F) VALUES (1, 1.2345, 7, 1.23, REPLICATE(CAST('a' AS VARCHAR(8000)), 5000), REPLICATE(CAST('a' AS VARCHAR(4000)), 4000), NULL, 9007199254740993, 1.5);\nGO\n"
        + $"CREATE PROCEDURE dbo.P AS BEGIN\nSELECT {expression} AS V FROM dbo.T;\nEND\nGO\n";
}
