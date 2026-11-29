using SilentScan.Core.Predicates;
using SilentScan.Tests.Support;

namespace SilentScan.Tests.Predicates;

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.WriteLossJsonValueNullRuleId)]
public sealed class WriteLossJsonValuePairedOracleTests : RuleOracle
{
    private const string Firing = "document-that-can-hold-a-long-value";

    protected override IReadOnlyList<Func<IFinding, IFinding>> ClaimMutations { get; } =
    [
        finding => ((WriteLossFinding)finding) with { ColumnName = "@other" },
        finding => ((WriteLossFinding)finding) with { SourcePath = "dbo.Other" },
    ];

    protected override IReadOnlyList<OracleCase> FiringCases { get; } =
    [
        new(Firing, "CREATE PROCEDURE dbo.P AS BEGIN DECLARE @src NVARCHAR(MAX) = N'{\"a\":\"' + CAST(REPLICATE(N'x', 4000) AS NVARCHAR(MAX)) + N'yy\"}'; SELECT JSON_VALUE(@src, '$.a') AS V; END\nGO\n", "EXEC dbo.P;"),
    ];

    protected override IReadOnlyList<SilentCase> SilentCases { get; } =
    [
        new(new("value-read-through-a-max-column", "CREATE PROCEDURE dbo.P AS BEGIN DECLARE @src NVARCHAR(MAX) = N'{\"a\":\"' + CAST(REPLICATE(N'x', 4000) AS NVARCHAR(MAX)) + N'yy\"}'; SELECT [v] AS V FROM OPENJSON(@src) WITH ([v] NVARCHAR(MAX) '$.a'); END\nGO\n", "EXEC dbo.P;"), Firing, OwnSetup: true),
    ];
}
