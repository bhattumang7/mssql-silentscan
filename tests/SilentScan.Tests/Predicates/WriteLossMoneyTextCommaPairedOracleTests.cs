using SilentScan.Core.Predicates;
using SilentScan.Tests.Support;

namespace SilentScan.Tests.Predicates;

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.WriteLossMoneyTextCommaRuleId)]
public sealed class WriteLossMoneyTextCommaPairedOracleTests : RuleOracle
{
    private const string Table = "CREATE TABLE dbo.T (C MONEY NULL);\nGO\n";

    protected override IReadOnlyList<Func<IFinding, IFinding>> ClaimMutations { get; } =
    [
        finding => ((WriteLossFinding)finding) with { ColumnName = "@other" },
        finding => ((WriteLossFinding)finding) with { SourcePath = "dbo.Other" },
    ];

    protected override IReadOnlyList<OracleCase> FiringCases { get; } =
    [
        new("decimal-comma-assigned-to-money", "CREATE PROCEDURE dbo.P AS BEGIN DECLARE @v MONEY; SET @v = '1,5'; SELECT @v AS V; END\nGO\n", "EXEC dbo.P;"),
        new("decimal-comma-written-to-a-money-column", Table + "CREATE PROCEDURE dbo.P AS BEGIN INSERT INTO dbo.T (C) VALUES ('12,34,5'); SELECT C AS V FROM dbo.T; END\nGO\n", "EXEC dbo.P;"),
    ];

    protected override IReadOnlyList<SilentCase> SilentCases { get; } =
    [
        new(new("comma-free-amount-assigned-to-money", "CREATE PROCEDURE dbo.P AS BEGIN DECLARE @v MONEY; SET @v = '12.5'; SELECT CAST(@v AS MONEY) AS V; END\nGO\n", "EXEC dbo.P;"), "decimal-comma-assigned-to-money", OwnSetup: true),
    ];
}
