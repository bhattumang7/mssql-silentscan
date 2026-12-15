using SilentScan.Tests.Support;

namespace SilentScan.Tests.Predicates;

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.ForcedParameterizationDoubleColonFunctionArgumentLiteralRuleId)]
public sealed class ForcedParameterizationDoubleColonFunctionArgumentLiteralPairedOracleTests : ForcedParameterizationPairedOracle
{
    private const string Kept = "double-colon-function-argument-value";

    protected override IReadOnlyList<OracleCase> FiringCases { get; } =
    [
        new(Kept, Setup, Splicing("N'SELECT DbId FROM ::fn_virtualfilestats(1, ' + CAST(@v AS NVARCHAR(10)) + N') WHERE DbId = 1'")),
    ];

    protected override IReadOnlyList<SilentCase> SilentCases { get; } =
    [
        new(new("value-in-a-schema-qualified-function-argument", Setup, Splicing("N'SELECT DbId FROM sys.fn_virtualfilestats(1, ' + CAST(@v AS NVARCHAR(10)) + N') WHERE DbId = 1'")), Kept),
        new(new("value-outside-the-double-colon-call", Setup, Splicing("N'SELECT DbId FROM ::fn_virtualfilestats(1, 7) WHERE DbId = ' + CAST(@v AS NVARCHAR(10))")), Kept),
    ];
}
