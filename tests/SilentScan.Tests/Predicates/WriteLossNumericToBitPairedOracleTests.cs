using SilentScan.Core.Predicates;
using SilentScan.Tests.Support;

namespace SilentScan.Tests.Predicates;

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.WriteLossNumericToBitRuleId)]
public sealed class WriteLossNumericToBitPairedOracleTests : RuleOracle
{
    private const string Table = "CREATE TABLE dbo.T (C BIT NULL);\nGO\n";

    protected override IReadOnlyList<Func<IFinding, IFinding>> ClaimMutations { get; } =
    [
        finding => ((WriteLossFinding)finding) with { ColumnName = "@other" },
        finding => ((WriteLossFinding)finding) with { SourcePath = "dbo.Other" },
    ];

    protected override IReadOnlyList<OracleCase> FiringCases { get; } =
    [
        new("number-assigned-to-a-bit-variable", "CREATE PROCEDURE dbo.P AS BEGIN DECLARE @src INT = 250; DECLARE @v BIT; SET @v = @src; SELECT CAST(@v AS INT) AS V; END\nGO\n", "EXEC dbo.P;"),
        new("number-written-to-a-bit-column", Table + "CREATE PROCEDURE dbo.P AS BEGIN DECLARE @src DECIMAL(9,2) = 12.50; INSERT INTO dbo.T (C) VALUES (@src); SELECT CAST(C AS INT) AS V FROM dbo.T; END\nGO\n", "EXEC dbo.P;"),
    ];

    protected override IReadOnlyList<SilentCase> SilentCases { get; } =
    [
        new(new("flag-assigned-to-a-bit-variable", "CREATE PROCEDURE dbo.P AS BEGIN DECLARE @src INT = 250; DECLARE @v BIT; SET @v = CASE WHEN @src > 0 THEN 1 ELSE 0 END; SELECT CAST(@v AS INT) AS V; END\nGO\n", "EXEC dbo.P;"), "number-assigned-to-a-bit-variable", OwnSetup: true),
        new(new("flag-written-to-a-bit-column", Table + "CREATE PROCEDURE dbo.P AS BEGIN INSERT INTO dbo.T (C) VALUES (1); SELECT CAST(C AS INT) AS V FROM dbo.T; END\nGO\n", "EXEC dbo.P;"), "number-written-to-a-bit-column", OwnSetup: true),
    ];
}
