using SilentScan.Core.Predicates;
using SilentScan.Tests.Support;

namespace SilentScan.Tests.Predicates;

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.WriteLossLengthTruncationRuleId)]
public sealed class WriteLossLengthTruncationPairedOracleTests : RuleOracle
{
    private const string Truncated = "CREATE PROCEDURE dbo.P AS BEGIN DECLARE @src VARCHAR(20) = 'HelloWorldHello'; DECLARE @v VARCHAR(5); SET @v = @src; SELECT @v AS V; END\nGO\n";

    private const string Fitting = "CREATE PROCEDURE dbo.P AS BEGIN DECLARE @src VARCHAR(5) = 'Hello'; DECLARE @v VARCHAR(5); SET @v = @src; SELECT @v AS V; END\nGO\n";

    private const string ReturnTruncated = "CREATE FUNCTION dbo.F() RETURNS VARCHAR(5) AS BEGIN DECLARE @src VARCHAR(20) = 'HelloWorldHello'; RETURN @src; END\nGO\n";

    private const string ReturnFitting = "CREATE FUNCTION dbo.F() RETURNS VARCHAR(5) AS BEGIN DECLARE @src VARCHAR(5) = 'Hello'; RETURN @src; END\nGO\n";

    private const string Truncating = "value-assigned-to-a-shorter-variable";

    private const string ReturnTruncating = "value-returned-through-a-shorter-return-type";

    private const string SelectTruncated = "CREATE PROCEDURE dbo.P AS BEGIN DECLARE @src VARCHAR(20) = 'HelloWorldHello'; DECLARE @v VARCHAR(5); SELECT @v = @src; SELECT @v AS V; END\nGO\n";

    private const string SelectFitting = "CREATE PROCEDURE dbo.P AS BEGIN DECLARE @src VARCHAR(5) = 'Hello'; DECLARE @v VARCHAR(5); SELECT @v = @src; SELECT @v AS V; END\nGO\n";

    private const string DefaultTruncated = "CREATE PROCEDURE dbo.P @v VARCHAR(5) = 'HelloWorldHello' AS BEGIN SELECT @v AS V; END\nGO\n";

    private const string DefaultFitting = "CREATE PROCEDURE dbo.P @v VARCHAR(5) = 'Hello' AS BEGIN SELECT @v AS V; END\nGO\n";

    private const string SelectTruncating = "value-selected-into-a-shorter-variable";

    private const string DefaultTruncating = "default-value-longer-than-the-parameter";

    private const string Table = "CREATE TABLE dbo.T (C VARCHAR(5) NULL);\nGO\n";

    private const string ColumnTruncated = Table + "CREATE PROCEDURE dbo.P AS BEGIN SET ANSI_WARNINGS OFF; DECLARE @src VARCHAR(20) = 'HelloWorldHello'; INSERT INTO dbo.T (C) VALUES (@src); SELECT C FROM dbo.T; END\nGO\n";

    private const string ColumnFitting = Table + "CREATE PROCEDURE dbo.P AS BEGIN SET ANSI_WARNINGS OFF; DECLARE @src VARCHAR(5) = 'Hello'; INSERT INTO dbo.T (C) VALUES (@src); SELECT C FROM dbo.T; END\nGO\n";

    private const string ColumnTruncating = "value-written-to-a-shorter-column-with-ansi-warnings-off";

    private const string ConversionTruncating = "conversion-without-a-length-of-a-longer-value";

    private const string IntegerOverflowing = "integer-converted-to-a-too-short-string";

    protected override IReadOnlyList<Func<IFinding, IFinding>> ClaimMutations { get; } =
    [
        finding => ((WriteLossFinding)finding) with { ColumnName = "@other" },
        finding => ((WriteLossFinding)finding) with { SourcePath = "dbo.Other" },
    ];

    protected override IReadOnlyList<OracleCase> FiringCases { get; } =
    [
        new(Truncating, Truncated, "EXEC dbo.P;"),
        new(ReturnTruncating, ReturnTruncated, "SELECT dbo.F() AS V;"),
        new(SelectTruncating, SelectTruncated, "EXEC dbo.P;"),
        new(DefaultTruncating, DefaultTruncated, "EXEC dbo.P;"),
        new(ColumnTruncating, ColumnTruncated, "EXEC dbo.P;"),
        new(ConversionTruncating, "CREATE PROCEDURE dbo.P AS BEGIN DECLARE @src VARCHAR(200) = REPLICATE('a', 100); SELECT CAST(@src AS VARCHAR) AS V; END\nGO\n", "EXEC dbo.P;"),
        new(IntegerOverflowing, "CREATE PROCEDURE dbo.P AS BEGIN DECLARE @src INT = 12345; SELECT CAST(@src AS VARCHAR(2)) AS V; END\nGO\n", "EXEC dbo.P;"),
        new("unsized-conversion-of-a-function-result", "CREATE PROCEDURE dbo.P AS BEGIN DECLARE @d DATETIMEOFFSET = '2024-01-02 03:04:05.1234567 +05:30'; SELECT CAST(SWITCHOFFSET(@d, '+01:00') AS VARCHAR) AS V; END\nGO\n", "EXEC dbo.P;", ConversionTruncating),
        new("integer-convert-too-short", "CREATE PROCEDURE dbo.P AS BEGIN DECLARE @src SMALLINT = 12345; SELECT CONVERT(CHAR(3), @src) AS V; END\nGO\n", "EXEC dbo.P;", IntegerOverflowing),
    ];

    protected override IReadOnlyList<SilentCase> SilentCases { get; } =
    [
        new(new("value-fits-the-variable", Fitting, "EXEC dbo.P;"), Truncating, OwnSetup: true),
        new(new("value-fits-the-return-type", ReturnFitting, "SELECT dbo.F() AS V;"), ReturnTruncating, OwnSetup: true),
        new(new("value-selected-fits-the-variable", SelectFitting, "EXEC dbo.P;"), SelectTruncating, OwnSetup: true),
        new(new("default-value-fits-the-parameter", DefaultFitting, "EXEC dbo.P;"), DefaultTruncating, OwnSetup: true),
        new(new("value-fits-the-column", ColumnFitting, "EXEC dbo.P;"), ColumnTruncating, OwnSetup: true),
        new(new("conversion-with-a-length-that-fits", "CREATE PROCEDURE dbo.P AS BEGIN DECLARE @src VARCHAR(200) = REPLICATE('a', 100); SELECT CAST(@src AS VARCHAR(200)) AS V; END\nGO\n", "EXEC dbo.P;"), ConversionTruncating, OwnSetup: true),
        new(new("integer-converted-to-a-long-enough-string", "CREATE PROCEDURE dbo.P AS BEGIN DECLARE @src INT = 12345; SELECT CAST(@src AS VARCHAR(11)) AS V; END\nGO\n", "EXEC dbo.P;"), IntegerOverflowing, OwnSetup: true),
    ];
}
