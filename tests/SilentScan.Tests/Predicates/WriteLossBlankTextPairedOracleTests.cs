using SilentScan.Core.Predicates;
using SilentScan.Tests.Support;

namespace SilentScan.Tests.Predicates;

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.WriteLossBlankTextRuleId)]
public sealed class WriteLossBlankTextPairedOracleTests : RuleOracle
{
    private const string Table = "CREATE TABLE dbo.T (C DATE NULL);\nGO\n";

    protected override IReadOnlyList<Func<IFinding, IFinding>> ClaimMutations { get; } =
    [
        finding => ((WriteLossFinding)finding) with { ColumnName = "@other" },
        finding => ((WriteLossFinding)finding) with { SourcePath = "dbo.Other" },
    ];

    protected override IReadOnlyList<OracleCase> FiringCases { get; } =
    [
        new("empty-string-assigned-to-a-number", "CREATE PROCEDURE dbo.P AS BEGIN DECLARE @v INT; SET @v = ''; SELECT @v AS V; END\nGO\n", "EXEC dbo.P;"),
        new("empty-string-written-to-a-date-column", Table + "CREATE PROCEDURE dbo.P AS BEGIN INSERT INTO dbo.T (C) VALUES (''); SELECT C AS V FROM dbo.T; END\nGO\n", "EXEC dbo.P;"),
    ];

    protected override IReadOnlyList<SilentCase> SilentCases { get; } =
    [
        new(new("empty-string-assigned-to-text", "CREATE PROCEDURE dbo.P AS BEGIN DECLARE @v VARCHAR(10); SET @v = ''; SELECT @v AS V; END\nGO\n", "EXEC dbo.P;"), "empty-string-assigned-to-a-number", OwnSetup: true),
        new(new("digits-assigned-to-a-number", "CREATE PROCEDURE dbo.P AS BEGIN DECLARE @v INT; SET @v = '5'; SELECT @v AS V; END\nGO\n", "EXEC dbo.P;"), "empty-string-assigned-to-a-number", OwnSetup: true),
    ];
}
