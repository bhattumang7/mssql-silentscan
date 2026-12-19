using SilentScan.Tests.Support;

namespace SilentScan.Tests.Predicates;

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.ForcedParameterizationJsonValuePathLiteralRuleId)]
public sealed class ForcedParameterizationJsonValuePathLiteralPairedOracleTests : ForcedParameterizationPairedOracle
{
    private const string Kept = "json-value-path-value";

    protected override IReadOnlyList<OracleCase> FiringCases { get; } =
    [
        new(Kept, Setup, Splicing("N'SELECT Id FROM dbo.T WHERE JSON_VALUE(Name, ''$.p' + CAST(@v AS NVARCHAR(10)) + N''') = ''x'''")),
    ];

    protected override IReadOnlyList<SilentCase> SilentCases { get; } =
    [
        new(new("json-value-compared-value", Setup, Splicing("N'SELECT Id FROM dbo.T WHERE JSON_VALUE(Name, ''$.p'') = ''$.p' + CAST(@v AS NVARCHAR(10)) + N''''")), Kept),
    ];
}
