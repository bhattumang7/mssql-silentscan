using SilentScan.Core.Predicates;
using SilentScan.Tests.Support;

namespace SilentScan.Tests.Predicates;

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.WriteLossConcatenationTruncationRuleId)]
public sealed class WriteLossConcatenationTruncationPairedOracleTests : RuleOracle
{
    protected override IReadOnlyList<Func<IFinding, IFinding>> ClaimMutations { get; } =
    [
        finding => ((WriteLossFinding)finding) with { ColumnName = "@other" },
        finding => ((WriteLossFinding)finding) with { SourcePath = "dbo.Other" },
    ];

    protected override IReadOnlyList<OracleCase> FiringCases { get; } =
    [
        new("bounded-parts-longer-than-the-cap", Module("VARCHAR(8000)", 8000, "@left + @right"), "EXEC dbo.P;"),
        new("bounded-parts-concatenated-by-a-function", Module("VARCHAR(8000)", 8000, "CONCAT(@left, @right)"), "EXEC dbo.P;"),
        new("repeated-string", Module("VARCHAR(8000)", 8000, "REPLICATE(@left, 2)"), "EXEC dbo.P;", "bounded-parts-concatenated-by-a-function"),
        new("spaces-appended", Module("VARCHAR(8000)", 8000, "@left + SPACE(100)"), "EXEC dbo.P;", "bounded-parts-longer-than-the-cap"),
        new("growth-that-depends-on-the-data", Module("VARCHAR(8000)", 8000, "REPLACE(@left, 'a', 'bb')"), "EXEC dbo.P;"),
        new("repeat-count-not-known", Module("VARCHAR(8000)", 8000, "REPLICATE(@left, DATALENGTH(@right) / 50)"), "EXEC dbo.P;", "growth-that-depends-on-the-data"),
        new("full-width-target-filled-past-the-cap", FullWidth("@left + @right"), "EXEC dbo.P;"),
        new("long-parts-hashed", Consumed("CONVERT(VARCHAR(64), HASHBYTES('SHA2_256', @left + @right), 2)"), "EXEC dbo.P;"),
        new("long-parts-cast-to-max", Consumed("DATALENGTH(CAST(@left + @right AS VARCHAR(MAX)))"), "EXEC dbo.P;"),
        new("bounded-binary-parts-longer-than-the-cap", BinaryModule("VARBINARY(5000)", "VARBINARY(5000)", "@left + @right"), "EXEC dbo.P;"),
        new("binary-part-with-a-max-part-cut-first", BinaryModule("VARBINARY(8000)", "VARBINARY(100)", "@left + @right + CAST(0x AS VARBINARY(MAX))"), "EXEC dbo.P;", "bounded-binary-parts-longer-than-the-cap"),
        new("long-binary-parts-hashed", BinaryConsumed("CONVERT(VARCHAR(64), HASHBYTES('SHA2_256', @left + @right), 2)"), "EXEC dbo.P;"),
    ];

    protected override IReadOnlyList<SilentCase> SilentCases { get; } =
    [
        new(new("a-max-part-first", Module("VARCHAR(8000)", 8000, "CAST(@left AS VARCHAR(MAX)) + @right"), "EXEC dbo.P;"), "bounded-parts-longer-than-the-cap", OwnSetup: true),
        new(new("bounded-parts-within-the-cap", Module("VARCHAR(100)", 100, "CONCAT(@left, @right)"), "EXEC dbo.P;"), "bounded-parts-concatenated-by-a-function", OwnSetup: true),
        new(new("replacement-that-cannot-grow", Module("VARCHAR(8000)", 8000, "REPLACE(@left, 'a', 'b')"), "EXEC dbo.P;"), "growth-that-depends-on-the-data", OwnSetup: true),
        new(new("a-max-binary-part-first", BinaryModule("VARBINARY(5000)", "VARBINARY(5000)", "CAST(@left AS VARBINARY(MAX)) + @right"), "EXEC dbo.P;"), "bounded-binary-parts-longer-than-the-cap", OwnSetup: true),
        new(new("binary-parts-within-the-cap", BinaryModule("VARBINARY(100)", "VARBINARY(100)", "@left + @right"), "EXEC dbo.P;"), "bounded-binary-parts-longer-than-the-cap", OwnSetup: true),
    ];

    private static string BinaryDeclarations(string leftType, string rightType) =>
        $"DECLARE @left {leftType} = CAST(REPLICATE(CAST('a' AS VARCHAR(MAX)), {BinaryLength(leftType)}) AS {leftType}), @right {rightType} = CAST(REPLICATE(CAST('b' AS VARCHAR(MAX)), {BinaryLength(rightType)}) AS {rightType});";

    private static int BinaryLength(string type) => int.Parse(type[(type.IndexOf('(') + 1)..^1], System.Globalization.CultureInfo.InvariantCulture);

    private static string BinaryConsumed(string expression) =>
        $"CREATE PROCEDURE dbo.P AS BEGIN {BinaryDeclarations("VARBINARY(5000)", "VARBINARY(5000)")} SELECT {expression} AS V; END\nGO\n";

    private static string BinaryModule(string leftType, string rightType, string expression) =>
        $"CREATE PROCEDURE dbo.P AS BEGIN {BinaryDeclarations(leftType, rightType)} DECLARE @target VARBINARY(MAX); SET @target = {expression}; SELECT DATALENGTH(@target) AS V; END\nGO\n";

    private static string Consumed(string expression) =>
        $"CREATE PROCEDURE dbo.P AS BEGIN DECLARE @left VARCHAR(8000) = REPLICATE('a', 8000), @right VARCHAR(100) = REPLICATE('b', 100); SELECT {expression} AS V; END\nGO\n";

    private static string FullWidth(string expression) =>
        $"CREATE PROCEDURE dbo.P AS BEGIN DECLARE @left VARCHAR(8000) = REPLICATE('a', 8000), @right VARCHAR(100) = REPLICATE('b', 100); DECLARE @target VARCHAR(8000); SET @target = {expression}; SELECT DATALENGTH(@target) AS V; END\nGO\n";

    private static string Module(string leftType, int leftLength, string expression) =>
        $"CREATE PROCEDURE dbo.P AS BEGIN DECLARE @left {leftType} = REPLICATE('a', {leftLength}), @right VARCHAR(100) = REPLICATE('b', 100); DECLARE @target VARCHAR(MAX); SET @target = {expression}; SELECT DATALENGTH(@target) AS V; END\nGO\n";
}
