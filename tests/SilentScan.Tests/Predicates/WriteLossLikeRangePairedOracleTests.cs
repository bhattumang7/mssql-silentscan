using SilentScan.Core.Predicates;
using SilentScan.Tests.Support;

namespace SilentScan.Tests.Predicates;

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.WriteLossLikeRangeRuleId)]
public sealed class WriteLossLikeRangePairedOracleTests : RuleOracle
{
    private const string Firing = "range-under-a-linguistic-collation";

    protected override IReadOnlyList<Func<IFinding, IFinding>> ClaimMutations { get; } =
    [
        finding => ((WriteLossFinding)finding) with { ColumnName = "@other" },
        finding => ((WriteLossFinding)finding) with { SourcePath = "dbo.Other" },
    ];

    protected override IReadOnlyList<OracleCase> FiringCases { get; } =
    [
        new(Firing, "CREATE PROCEDURE dbo.P AS BEGIN DECLARE @src NVARCHAR(10) = NCHAR(178); IF @src LIKE '[0-9]' SELECT 1 AS V ELSE SELECT 0 AS V; END\nGO\n", "EXEC dbo.P;"),
        new("range-searched-by-position", "CREATE PROCEDURE dbo.P AS BEGIN DECLARE @src NVARCHAR(10) = NCHAR(178); SELECT PATINDEX('%[^0-9]%', @src) AS V; END\nGO\n", "EXEC dbo.P;", "range-under-a-linguistic-collation"),
    ];

    protected override IReadOnlyList<SilentCase> SilentCases { get; } =
    [
        new(new("range-under-a-binary-collation", "CREATE PROCEDURE dbo.P AS BEGIN DECLARE @src NVARCHAR(10) = NCHAR(178); IF @src COLLATE Latin1_General_BIN2 LIKE '[0-9]' SELECT 1 AS V ELSE SELECT 0 AS V; END\nGO\n", "EXEC dbo.P;"), Firing, OwnSetup: true),
        new(new("range-bracket-made-literal-by-escape", "CREATE PROCEDURE dbo.P AS BEGIN DECLARE @src NVARCHAR(10) = NCHAR(178); IF @src LIKE '![0-9]' ESCAPE '!' SELECT 1 AS V ELSE SELECT 0 AS V; END\nGO\n", "EXEC dbo.P;"), Firing, OwnSetup: true),
    ];
}
