using SilentScan.Tests.Support;

namespace SilentScan.Tests.Predicates;

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.ForcedParameterizationArithmeticOperandLiteralRuleId)]
public sealed class ForcedParameterizationArithmeticOperandLiteralPairedOracleTests : ForcedParameterizationPairedOracle
{
    private const string Kept = "value-in-an-arithmetic-operand";

    protected override IReadOnlyList<OracleCase> FiringCases { get; } =
    [
        new(Kept, Setup, Splicing("N'SELECT Id FROM dbo.T WHERE Id = 1 AND Val = Val + ' + CAST(@v AS NVARCHAR(10))")),
        new("value-subtracted-from-a-column", Setup, Splicing("N'SELECT Id FROM dbo.T WHERE Id = 1 AND Val = Val - ' + CAST(@v AS NVARCHAR(10))"), Kept),
        new("value-multiplying-a-column", Setup, Splicing("N'SELECT Id FROM dbo.T WHERE Id = 1 AND Val = Val * ' + CAST(@v AS NVARCHAR(10))"), Kept),
        new("value-dividing-a-column", Setup, Splicing("N'SELECT Id FROM dbo.T WHERE Id = 1 AND Val = Val / ' + CAST(@v AS NVARCHAR(10))"), Kept),
        new("value-taken-modulo-of-a-column", Setup, Splicing("N'SELECT Id FROM dbo.T WHERE Id = 1 AND Val = Val % ' + CAST(@v AS NVARCHAR(10))"), Kept),
        new("value-in-a-string-concatenation", Setup, Splicing("N'SELECT Id FROM dbo.T WHERE Id = 1 AND Name = Name + ''x' + CAST(@v AS NVARCHAR(10)) + N''''"), Kept),
        new("value-in-a-constant-expression", Setup, Splicing("N'SELECT Id FROM dbo.T WHERE Id = 1 AND Val = ' + CAST(@v AS NVARCHAR(10)) + N' + 1'"), Kept),
        new("value-in-a-case-operand", Setup, Splicing("N'SELECT Id FROM dbo.T WHERE Id = 1 AND Val = Val + CASE WHEN Id = 1 THEN ' + CAST(@v AS NVARCHAR(10)) + N' ELSE 0 END'"), Kept),
        new("value-in-an-assignment", Setup, Splicing("N'UPDATE dbo.T SET Val = Val + ' + CAST(@v AS NVARCHAR(10)) + N' WHERE Id = 1'"), Kept),
        new("value-in-a-join-statement", Setup, Splicing("N'SELECT a.Id FROM dbo.T AS a JOIN dbo.T AS b ON b.Id = a.Id WHERE a.Val = a.Val + ' + CAST(@v AS NVARCHAR(10))"), Kept),
    ];

    protected override IReadOnlyList<SilentCase> SilentCases { get; } =
    [
        new(new("value-in-a-bitwise-operand", Setup, Splicing("N'SELECT Id FROM dbo.T WHERE Id = 1 AND Val = (Val | ' + CAST(@v AS NVARCHAR(10)) + N')'")), Kept),
        new(new("value-beside-a-column-in-a-function", Setup, Splicing("N'SELECT Id FROM dbo.T WHERE Id = 1 AND Val = ISNULL(Val, ' + CAST(@v AS NVARCHAR(10)) + N') + 1'")), Kept),
        new(new("value-in-a-lone-arithmetic-operand", Setup, Splicing("N'SELECT Id FROM dbo.T WHERE Val = Val + ' + CAST(@v AS NVARCHAR(10))")), Kept),
        new(new("comparison-value", Setup, Splicing("N'SELECT Id FROM dbo.T WHERE Val = ' + CAST(@v AS NVARCHAR(10))")), Kept),
    ];
}
