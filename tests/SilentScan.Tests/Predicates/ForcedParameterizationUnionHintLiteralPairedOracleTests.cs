using SilentScan.Tests.Support;

namespace SilentScan.Tests.Predicates;

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.ForcedParameterizationUnionHintLiteralRuleId)]
public sealed class ForcedParameterizationUnionHintLiteralPairedOracleTests : ForcedParameterizationPairedOracle
{
    private const string Kept = "value-beside-a-union-hint";

    protected override IReadOnlyList<OracleCase> FiringCases { get; } =
    [
        new(Kept, Setup, Splicing("N'SELECT Id FROM dbo.T WHERE Val = ' + CAST(@v AS NVARCHAR(10)) + N' UNION SELECT Id FROM dbo.T WHERE Id = 1 OPTION (HASH UNION)'")),
    ];

    protected override IReadOnlyList<SilentCase> SilentCases { get; } =
    [
        new(new("value-in-a-union-without-a-hint", Setup, Splicing("N'SELECT Id FROM dbo.T WHERE Val = ' + CAST(@v AS NVARCHAR(10)) + N' UNION SELECT Id FROM dbo.T WHERE Id = 1'")), Kept),
    ];
}
