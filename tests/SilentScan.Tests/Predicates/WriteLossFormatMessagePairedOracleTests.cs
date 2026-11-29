using SilentScan.Core.Predicates;
using SilentScan.Tests.Support;

namespace SilentScan.Tests.Predicates;

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.WriteLossFormatMessageRuleId)]
public sealed class WriteLossFormatMessagePairedOracleTests : RuleOracle
{
    private const string Firing = "long-value-formatted-into-a-message";

    protected override IReadOnlyList<Func<IFinding, IFinding>> ClaimMutations { get; } =
    [
        finding => ((WriteLossFinding)finding) with { ColumnName = "@other" },
        finding => ((WriteLossFinding)finding) with { SourcePath = "dbo.Other" },
    ];

    protected override IReadOnlyList<OracleCase> FiringCases { get; } =
    [
        new(Firing, "CREATE PROCEDURE dbo.P AS BEGIN DECLARE @src NVARCHAR(MAX) = REPLICATE(N'a', 3000); SELECT FORMATMESSAGE(N'%s', @src) AS V; END\nGO\n", "EXEC dbo.P;"),
    ];

    protected override IReadOnlyList<SilentCase> SilentCases { get; } =
    [
        new(new("long-value-concatenated-instead", "CREATE PROCEDURE dbo.P AS BEGIN DECLARE @src NVARCHAR(MAX) = REPLICATE(N'a', 3000); SELECT CONCAT(N'', @src) AS V; END\nGO\n", "EXEC dbo.P;"), Firing, OwnSetup: true),
    ];
}
