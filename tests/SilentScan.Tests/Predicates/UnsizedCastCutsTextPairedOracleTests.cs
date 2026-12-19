using SilentScan.Core.Predicates;
using SilentScan.Tests.Support;

namespace SilentScan.Tests.Predicates;

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.ControlFlowRiskUnsizedCastCutsTextRuleId)]
public sealed class UnsizedCastCutsTextPairedOracleTests : RuleOracle
{
    private const string Fired = "cast-of-a-long-column-to-unsized-varchar";

    private const string Statement = "EXEC dbo.P;";

    protected override IReadOnlyList<Func<IFinding, IFinding>> ClaimMutations { get; } =
    [
        finding => ((ControlFlowRiskFinding)finding) with { SourcePath = "dbo.Other" },
        finding => ((ControlFlowRiskFinding)finding) with { RewritableFragmentText = "CAST(Never AS VARCHAR)" },
    ];

    protected override IReadOnlyList<OracleCase> FiringCases { get; } =
    [
        new(Fired, Module("CAST(S AS VARCHAR)", "VARCHAR(100)"), Statement),
        new("convert-of-a-max-column-to-unsized-nvarchar", Module("CONVERT(NVARCHAR, S)", "NVARCHAR(MAX)"), Statement),
        new("cast-of-a-long-binary-to-unsized-varbinary",
            "CREATE TABLE dbo.T (B VARBINARY(100) NOT NULL);\nGO\nINSERT INTO dbo.T (B) VALUES (CAST(REPLICATE('a', 40) AS VARBINARY(100)));\nGO\nCREATE PROCEDURE dbo.P AS BEGIN\nSELECT CAST(B AS VARBINARY) AS V FROM dbo.T;\nEND\nGO\n",
            Statement),
        new("cast-of-a-long-binary-to-unsized-varchar",
            "CREATE TABLE dbo.T (B VARBINARY(100) NOT NULL);\nGO\nINSERT INTO dbo.T (B) VALUES (CAST(REPLICATE('a', 40) AS VARBINARY(100)));\nGO\nCREATE PROCEDURE dbo.P AS BEGIN\nSELECT CAST(B AS VARCHAR) AS V FROM dbo.T;\nEND\nGO\n",
            Statement, "cast-of-a-long-binary-to-unsized-varbinary"),
    ];

    protected override IReadOnlyList<SilentCase> SilentCases { get; } =
    [
        new(new("cast-of-a-short-column-to-unsized-varchar", Module("CAST(S AS VARCHAR)", "VARCHAR(30)"), Statement), Fired, OwnSetup: true),
        new(new("cast-of-a-long-column-to-sized-varchar", Module("CAST(S AS VARCHAR(100))", "VARCHAR(100)"), Statement), Fired, OwnSetup: true),
    ];

    private static string Module(string expression, string type) =>
        $"CREATE TABLE dbo.T (S {type} NOT NULL);\nGO\nINSERT INTO dbo.T (S) VALUES (REPLICATE('a', 30));\nUPDATE dbo.T SET S = S + CASE WHEN COL_LENGTH('dbo.T', 'S') <> 30 THEN 'tail' ELSE '' END;\nGO\n"
        + $"CREATE PROCEDURE dbo.P AS BEGIN\nSELECT {expression} AS V FROM dbo.T;\nEND\nGO\n";
}
