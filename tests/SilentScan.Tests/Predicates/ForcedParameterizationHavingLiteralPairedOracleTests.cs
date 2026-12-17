using SilentScan.Tests.Support;

namespace SilentScan.Tests.Predicates;

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.ForcedParameterizationHavingLiteralRuleId)]
public sealed class ForcedParameterizationHavingLiteralPairedOracleTests : ForcedParameterizationPairedOracle
{
    private const string Kept = "having-value";

    protected override IReadOnlyList<OracleCase> FiringCases { get; } =
    [
        new("value-in-a-having-list", Setup, Splicing("N'SELECT Val FROM dbo.T GROUP BY Val HAVING MAX(Name) IN (''' + CAST(@v AS NVARCHAR(10)) + N''', ''z'')'")),
        new(Kept, Setup, Splicing("N'SELECT Val FROM dbo.T GROUP BY Val HAVING MAX(Name) > ''' + CAST(@v AS NVARCHAR(10)) + N''''")),
        new("value-nested-in-a-having-aggregate", Setup, Splicing("N'SELECT Val FROM dbo.T GROUP BY Val HAVING MAX(CONCAT(Name, ''' + CAST(@v AS NVARCHAR(10)) + N''')) > ''z'''"), Kept),
        new("value-inside-a-having-subquery", Setup, Splicing("N'SELECT Val FROM dbo.T GROUP BY Val HAVING Val IN (SELECT i.Val FROM dbo.T AS i WHERE i.Name = ''' + CAST(@v AS NVARCHAR(10)) + N''')'"), Kept),
    ];

    protected override IReadOnlyList<SilentCase> SilentCases { get; } =
    [
        new(new("where-value", Setup, Splicing("N'SELECT Val FROM dbo.T WHERE Name > ''' + CAST(@v AS NVARCHAR(10)) + N''' GROUP BY Val'")), Kept),
    ];
}
