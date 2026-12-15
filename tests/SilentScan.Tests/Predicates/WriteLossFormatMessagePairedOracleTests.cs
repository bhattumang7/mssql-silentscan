using SilentScan.Core.Predicates;
using SilentScan.Tests.Support;

namespace SilentScan.Tests.Predicates;

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.WriteLossFormatMessageRuleId)]
public sealed class WriteLossFormatMessagePairedOracleTests : RuleOracle
{
    private const string Firing = "long-value-formatted-into-a-message";

    private const string Statement = "EXEC dbo.P;";

    protected override IReadOnlyList<Func<IFinding, IFinding>> ClaimMutations { get; } =
    [
        finding => ((WriteLossFinding)finding) with { ColumnName = "@other" },
        finding => ((WriteLossFinding)finding) with { SourcePath = "dbo.Other" },
    ];

    protected override IReadOnlyList<OracleCase> FiringCases { get; } =
    [
        new(Firing, Module("NVARCHAR(MAX)", "N'%s'"), Statement),
        new("non-unicode-value-formatted-into-a-message", Module("VARCHAR(3000)", "N'%s'"), Statement),
        new("value-between-literal-text", Module("NVARCHAR(MAX)", "N'<%s>'"), Statement),
    ];

    protected override IReadOnlyList<SilentCase> SilentCases { get; } =
    [
        new(new("long-value-concatenated-instead", "CREATE PROCEDURE dbo.P AS BEGIN DECLARE @src NVARCHAR(MAX) = REPLICATE(N'a', 3000); SELECT CONCAT(N'', @src) AS V; END\nGO\n", Statement), Firing, OwnSetup: true),
        new(new("precision-below-the-cap", Module("NVARCHAR(MAX)", "N'%.100s'"), Statement), Firing, OwnSetup: true),
        new(new("format-without-a-placeholder", Module("NVARCHAR(MAX)", "N'hi'"), Statement), Firing, OwnSetup: true),
    ];

    private static string Module(string type, string format) =>
        $"CREATE PROCEDURE dbo.P AS BEGIN DECLARE @src {type} = REPLICATE(CONVERT({type}, N'a'), 3000); SELECT FORMATMESSAGE({format}, @src) AS V; END\nGO\n";
}
