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
        new("value-in-an-update-with-a-union-hint", Setup, Splicing("N'UPDATE dbo.T SET Name = ''x'' WHERE Val = ' + CAST(@v AS NVARCHAR(10)) + N' OPTION (MERGE UNION)'"), Kept),
        new("value-in-a-delete-with-a-union-hint", Setup, Splicing("N'DELETE FROM dbo.T WHERE Val = ' + CAST(@v AS NVARCHAR(10)) + N' AND Id < 0 OPTION (CONCAT UNION)'"), Kept),
        new("value-in-an-insert-with-a-union-hint", Setup, Splicing("N'INSERT INTO dbo.T (Id, Name, Val) SELECT Id + 1000, Name, Val FROM dbo.T WHERE Val = ' + CAST(@v AS NVARCHAR(10)) + N' OPTION (HASH UNION)'"), Kept),
        new("value-in-a-common-table-expression-with-a-union-hint", Setup, Splicing("N'WITH c AS (SELECT Id FROM dbo.T WHERE Val = ' + CAST(@v AS NVARCHAR(10)) + N') SELECT Id FROM c UNION SELECT Id FROM dbo.T OPTION (HASH UNION)'"), Kept),
    ];

    protected override IReadOnlyList<SilentCase> SilentCases { get; } =
    [
        new(new("value-in-a-union-without-a-hint", Setup, Splicing("N'SELECT Id FROM dbo.T WHERE Val = ' + CAST(@v AS NVARCHAR(10)) + N' UNION SELECT Id FROM dbo.T WHERE Id = 1'")), Kept),
        new(new("value-in-an-update-with-another-hint", Setup, Splicing("N'UPDATE dbo.T SET Name = ''x'' WHERE Val = ' + CAST(@v AS NVARCHAR(10)) + N' OPTION (MAXDOP 1)'")), Kept),
    ];
}
