using SilentScan.Tests.Support;

namespace SilentScan.Tests.Predicates;

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.ForcedParameterizationLikePatternLiteralRuleId)]
public sealed class ForcedParameterizationLikePatternPairedOracleTests : ForcedParameterizationPairedOracle
{
    private const string Kept = "like-pattern-value";

    protected override IReadOnlyList<OracleCase> FiringCases { get; } =
    [
        new(Kept, Setup, Splicing("N'SELECT Id FROM dbo.T WHERE Name LIKE ''' + CAST(@v AS NVARCHAR(10)) + N'%'''")),
        new("like-escape-value", Setup, Splicing("N'SELECT Id FROM dbo.T WHERE Name LIKE ''a!%'' ESCAPE ''' + CAST(@v AS NVARCHAR(10)) + N''''"), Kept),
        new("like-pattern-expression-value", Setup, Splicing("N'SELECT Id FROM dbo.T WHERE Name LIKE UPPER(''' + CAST(@v AS NVARCHAR(10)) + N''') + ''%'''"), Kept),
        new("like-pattern-subquery-value", Setup, Splicing("N'SELECT Id FROM dbo.T WHERE Name LIKE (SELECT MAX(Name) FROM dbo.T WHERE Val = ' + CAST(@v AS NVARCHAR(10)) + N')'"), Kept),
    ];

    protected override IReadOnlyList<SilentCase> SilentCases { get; } =
    [
        new(new("comparison-value", Setup, Splicing("N'SELECT Id FROM dbo.T WHERE Name = ''' + CAST(@v AS NVARCHAR(10)) + N'%'''")), Kept),
    ];
}
