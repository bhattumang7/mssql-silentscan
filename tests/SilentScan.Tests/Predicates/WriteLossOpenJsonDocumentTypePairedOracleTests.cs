using SilentScan.Core.Predicates;
using SilentScan.Tests.Support;

namespace SilentScan.Tests.Predicates;

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.WriteLossOpenJsonRuleId)]
public sealed class WriteLossOpenJsonDocumentTypePairedOracleTests : RuleOracle
{
    private const string Firing = "column-shorter-than-a-json-document";

    protected override int? MinimumCompatibilityLevel => 170;

    protected override IReadOnlyList<Func<IFinding, IFinding>> ClaimMutations { get; } =
    [
        finding => ((WriteLossFinding)finding) with { ColumnName = "@other" },
        finding => ((WriteLossFinding)finding) with { SourcePath = "dbo.Other" },
    ];

    protected override IReadOnlyList<OracleCase> FiringCases { get; } =
    [
        new(Firing, "CREATE PROCEDURE dbo.P AS BEGIN DECLARE @src JSON = N'{\"a\":\"abcdefgh\"}' + REPLICATE(N' ', 20); SELECT a AS V FROM OPENJSON(@src) WITH (a NVARCHAR(3)); END\nGO\n", "EXEC dbo.P;"),
    ];

    protected override IReadOnlyList<SilentCase> SilentCases { get; } =
    [
        new(new("unbounded-column", "CREATE PROCEDURE dbo.P AS BEGIN DECLARE @src JSON = N'{\"a\":\"abcdefgh\"}' + REPLICATE(N' ', 20); SELECT a AS V FROM OPENJSON(@src) WITH (a NVARCHAR(MAX)); END\nGO\n", "EXEC dbo.P;"), Firing, OwnSetup: true),
    ];
}
