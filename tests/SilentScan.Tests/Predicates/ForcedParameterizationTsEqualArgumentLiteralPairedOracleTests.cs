using SilentScan.Tests.Support;

namespace SilentScan.Tests.Predicates;

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.ForcedParameterizationTsEqualArgumentLiteralRuleId)]
public sealed class ForcedParameterizationTsEqualArgumentLiteralPairedOracleTests : ForcedParameterizationPairedOracle
{
    private const string Kept = "tsequal-argument-value";

    private const string StampSetup = Setup + "\n" + """
        CREATE TABLE dbo.Z (Id INT NOT NULL, Ts ROWVERSION);
        GO
        """;

    protected override IReadOnlyList<OracleCase> FiringCases { get; } =
    [
        new(Kept, StampSetup, Splicing("N'SELECT Id FROM dbo.Z WHERE Id = 1 AND TSEQUAL(Ts, CAST(' + CAST(@v AS NVARCHAR(10)) + N' AS BINARY(8)))'")),
    ];

    protected override IReadOnlyList<SilentCase> SilentCases { get; } =
    [
        new(new("value-outside-the-tsequal-call", StampSetup, Splicing("N'SELECT Id FROM dbo.Z WHERE Id = ' + CAST(@v AS NVARCHAR(10)) + N' AND TSEQUAL(Ts, CAST(7 AS BINARY(8)))'")), Kept),
    ];
}
