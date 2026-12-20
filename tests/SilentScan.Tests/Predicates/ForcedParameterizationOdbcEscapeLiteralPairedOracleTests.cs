using SilentScan.Tests.Support;

namespace SilentScan.Tests.Predicates;

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.ForcedParameterizationOdbcEscapeLiteralRuleId)]
public sealed class ForcedParameterizationOdbcEscapeLiteralPairedOracleTests : ForcedParameterizationPairedOracle
{
    private const string Kept = "odbc-literal-value";

    protected override IReadOnlyList<OracleCase> FiringCases { get; } =
    [
        new(Kept, Setup, Splicing("N'SELECT Id FROM dbo.T WHERE D >= {d ''2020-01-0' + CAST(@v AS NVARCHAR(10)) + N'''} AND Val > 0'")),
        new("odbc-timestamp-value", Setup, Splicing("N'SELECT Id FROM dbo.T WHERE D >= {ts ''2020-01-01 00:00:0' + CAST(@v AS NVARCHAR(10)) + N'''} AND Val > 0'"), Kept),
    ];

    protected override IReadOnlyList<SilentCase> SilentCases { get; } =
    [
        new(new("comparison-value", Setup, Splicing("N'SELECT Id FROM dbo.T WHERE D >= {d ''2020-01-07''} AND Val = ' + CAST(@v AS NVARCHAR(10))")), Kept),
    ];
}
