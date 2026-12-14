using SilentScan.Tests.Support;

namespace SilentScan.Tests.Predicates;

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.ForcedParameterizationDmlOutputListLiteralRuleId)]
public sealed class ForcedParameterizationDmlOutputListLiteralPairedOracleTests : ForcedParameterizationPairedOracle
{
    private const string Kept = "output-list-value";

    private const string Sink = Setup + """

        CREATE TABLE dbo.Sink (Tag VARCHAR(20) NULL);
        GO
        """;

    protected override IReadOnlyList<OracleCase> FiringCases { get; } =
    [
        new(Kept, Setup, Splicing("N'UPDATE dbo.T SET Val = 1 OUTPUT ''' + CAST(@v AS NVARCHAR(10)) + N''' AS Tag'")),
        new("output-list-expression-value", Setup, Splicing("N'UPDATE dbo.T SET Val = 1 OUTPUT inserted.Id + ' + CAST(@v AS NVARCHAR(10)) + N' AS Tag'"), Kept),
        new("output-into-value", Sink, Splicing("N'UPDATE dbo.T SET Val = 1 OUTPUT ''' + CAST(@v AS NVARCHAR(10)) + N''' INTO dbo.Sink (Tag)'"), Kept),
    ];

    protected override IReadOnlyList<SilentCase> SilentCases { get; } =
    [
        new(new("assigned-value", Setup, Splicing("N'UPDATE dbo.T SET Name = ''' + CAST(@v AS NVARCHAR(10)) + N''''")), Kept),
        new(new("assigned-value-beside-output-into", Sink, Splicing("N'UPDATE dbo.T SET Name = ''' + CAST(@v AS NVARCHAR(10)) + N''' OUTPUT inserted.Name INTO dbo.Sink (Tag)'")), "output-into-value"),
    ];
}
