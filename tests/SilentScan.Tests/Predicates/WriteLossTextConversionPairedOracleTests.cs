using SilentScan.Core.Predicates;
using SilentScan.Tests.Support;

namespace SilentScan.Tests.Predicates;

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.WriteLossTextConversionRuleId)]
public sealed class WriteLossTextConversionPairedOracleTests : RuleOracle
{
    private const string Table = "CREATE TABLE dbo.T (C VARCHAR(40) NULL);\nGO\n";

    protected override IReadOnlyList<Func<IFinding, IFinding>> ClaimMutations { get; } =
    [
        finding => ((WriteLossFinding)finding) with { ColumnName = "@other" },
        finding => ((WriteLossFinding)finding) with { SourcePath = "dbo.Other" },
    ];

    protected override IReadOnlyList<OracleCase> FiringCases { get; } =
    [
        new("value-converted-to-a-string-variable", "CREATE PROCEDURE dbo.P AS BEGIN DECLARE @src MONEY = 10.1299; DECLARE @v VARCHAR(40); SET @v = @src; SELECT @v AS V; END\nGO\n", "EXEC dbo.P;"),
        new("value-converted-to-a-string-column", Table + "CREATE PROCEDURE dbo.P AS BEGIN DECLARE @src FLOAT = 1234567.891; INSERT INTO dbo.T (C) VALUES (@src); SELECT C FROM dbo.T; END\nGO\n", "EXEC dbo.P;"),
        new("value-passed-to-concat", "CREATE PROCEDURE dbo.P AS BEGIN DECLARE @src FLOAT = 1234567.891; SELECT CONCAT('v=', @src) AS V; END\nGO\n", "EXEC dbo.P;"),
        new("column-passed-to-concat", "CREATE TABLE dbo.S (M MONEY NULL);\nGO\nINSERT dbo.S (M) VALUES (10.1299);\nGO\nCREATE PROCEDURE dbo.P AS BEGIN SELECT CONCAT(M, 'x') AS V FROM dbo.S; END\nGO\n", "EXEC dbo.P;", "value-passed-to-concat"),
        new("value-cast-to-text-without-a-style", "CREATE PROCEDURE dbo.P AS BEGIN DECLARE @src FLOAT = 1234567.891; SELECT CAST(@src AS VARCHAR(40)) AS V; END\nGO\n", "EXEC dbo.P;"),
        new("money-converted-without-a-style", "CREATE PROCEDURE dbo.P AS BEGIN DECLARE @src MONEY = 10.1299; SELECT CONVERT(VARCHAR(40), @src) AS V; END\nGO\n", "EXEC dbo.P;", "value-cast-to-text-without-a-style"),
        new("column-cast-without-a-style", "CREATE TABLE dbo.S (D DATETIME NULL);\nGO\nINSERT dbo.S (D) VALUES ('20200303 10:20:30');\nGO\nCREATE PROCEDURE dbo.P AS BEGIN SELECT CAST(D AS VARCHAR(40)) AS V FROM dbo.S; END\nGO\n", "EXEC dbo.P;", "value-cast-to-text-without-a-style"),
    ];

    protected override IReadOnlyList<SilentCase> SilentCases { get; } =
    [
        new(new("converted-before-concat", "CREATE PROCEDURE dbo.P AS BEGIN DECLARE @src FLOAT = 1234567.891; SELECT CONCAT('v=', CONVERT(VARCHAR(30), @src, 3)) AS V; END\nGO\n", "EXEC dbo.P;"), "value-passed-to-concat", OwnSetup: true),
        new(new("literal-that-survives-the-text-form", "CREATE PROCEDURE dbo.P AS BEGIN DECLARE @v VARCHAR(40); SET @v = 1.5e0; SELECT @v AS V; END\nGO\n", "EXEC dbo.P;"), "value-converted-to-a-string-variable", OwnSetup: true),
        new(new("literal-that-survives-the-column-text-form", Table + "CREATE PROCEDURE dbo.P AS BEGIN INSERT INTO dbo.T (C) VALUES (1.5e0); SELECT C FROM dbo.T; END\nGO\n", "EXEC dbo.P;"), "value-converted-to-a-string-column", OwnSetup: true),
        new(new("value-converted-with-a-style", "CREATE PROCEDURE dbo.P AS BEGIN DECLARE @src DATETIME = '20200303 10:20:30'; SELECT CONVERT(VARCHAR(23), @src, 121) AS V; END\nGO\n", "EXEC dbo.P;"), "value-cast-to-text-without-a-style", OwnSetup: true),
    ];
}
