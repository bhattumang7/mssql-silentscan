using SilentScan.Core.Predicates;
using SilentScan.Tests.Support;

namespace SilentScan.Tests.Predicates;

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.Tier1FunctionWrappedColumnRuleId)]
[Trait("Rule", FindingRuleIds.Tier1CastOrConvertOnColumnRuleId)]
public sealed class WrapperReducedToBareColumnEngineAgreementTests : OracleTestFixture
{
    private const int NoPlanBecauseOfHints = 8622;

    private sealed record WrapperCase(string Name, string Index, string Predicate, bool Seekable);

    private static readonly WrapperCase[] Cases =
    [
        new("Iif_TrueConstant", "IX_Ni", "IIF(1 = 1, Ni, 0) = 5", true),
        new("Iif_FalseConstant", "IX_Ni", "IIF(1 = 0, 0, Ni) = 5", true),
        new("Iif_MixedNumericLiteralsInCondition", "IX_Ni", "IIF(1 = 1.0, Ni, NULL) = 5", true),
        new("Iif_ComparisonOperatorConstant", "IX_Ni", "IIF(2 > 1, Ni, 0) = 5", true),
        new("Iif_NotOfConstant", "IX_Ni", "IIF(NOT (1 = 1), 0, Ni) = 5", true),
        new("Iif_OrWithTrueConstant", "IX_Ni", "IIF(@i = 1 OR 1 = 1, Ni, 0) = 5", true),
        new("Iif_AndWithFalseConstant", "IX_Ni", "IIF(1 = 0 AND @i = 1, 0, Ni) = 5", true),
        new("Iif_ConstantWithNullableColumn", "IX_Nu", "IIF(1 = 1, Nu, 0) = 5", true),
        new("Iif_ConstantWithStringBranchOnNumericColumn", "IX_Ni", "IIF(1 = 1, Ni, 'a') = 5", true),
        new("Iif_ConstantWithDecimalBranchOnSmallint", "IX_Sm", "IIF(1 = 1, Sm, 0.5) = 5", true),
        new("Iif_ConstantWithLongStringBranchOnString", "IX_Vc", "IIF(1 = 1, Vc, 'abcdefghijklmnop') = '5'", true),
        new("Iif_ConstantInBetween", "IX_Ni", "IIF(1 = 1, Ni, 0) BETWEEN 5 AND 6", true),
        new("Iif_ConstantInList", "IX_Ni", "IIF(1 = 1, Ni, 0) IN (5, 6)", true),
        new("Iif_ConstantAgainstVariable", "IX_Ni", "IIF(1 = 1, Ni, 0) = @i", true),
        new("Iif_NestedConstant", "IX_Ni", "IIF(1 = 1, IIF(1 = 1, Ni, 0), 0) = 5", true),
        new("Iif_SameColumnBothBranches", "IX_Ni", "IIF(@i = 1, Ni, Ni) = 5", true),
        new("Iif_SameNullableColumnBothBranches", "IX_Nu", "IIF(@i = 1, Nu, Nu) = 5", true),
        new("Iif_SameColumnParenthesized", "IX_Ni", "IIF(@i = 1, Ni, (Ni)) = 5", true),
        new("Iif_VariableCondition", "IX_Ni", "IIF(@i = 1, Ni, 0) = 5", false),
        new("Iif_AndWithTrueConstant", "IX_Ni", "IIF(1 = 1 AND @i = 1, Ni, 0) = 5", false),
        new("Iif_OrWithFalseConstant", "IX_Ni", "IIF(1 = 0 OR @i = 1, Ni, 0) = 5", false),
        new("Iif_ConstantStringBranchOnStringColumn", "IX_Vc", "IIF(1 = 1, Vc, 0) = '5'", false),
        new("Iif_ConstantNationalBranchOnStringColumn", "IX_Vc", "IIF(1 = 1, Vc, N'a') = '5'", false),
        new("Iif_ColumnComparedInCondition", "IX_Ni", "IIF(Ni = Ni, Ni, 0) = 5", false),
        new("Iif_ConstantThenArithmetic", "IX_Ni", "IIF(1 = 1, Ni, 0) + 0 = 5", false),
        new("Case_SearchedTrueConstantWithoutElse", "IX_Ni", "CASE WHEN 1 = 1 THEN Ni END = 5", true),
        new("Case_SearchedTrueConstantWithElse", "IX_Ni", "CASE WHEN 1 = 1 THEN Ni ELSE 0 END = 5", true),
        new("Case_SearchedFalseConstantsThenElse", "IX_Ni", "CASE WHEN 1 = 0 THEN 0 WHEN 1 = 0 THEN 1 ELSE Ni END = 5", true),
        new("Case_SearchedFalseThenTrueConstant", "IX_Ni", "CASE WHEN 1 = 0 THEN 3 WHEN 1 = 1 THEN Ni ELSE 0 END = 5", true),
        new("Case_SearchedSameColumnEverywhere", "IX_Ni", "CASE WHEN @i = 1 THEN Ni ELSE Ni END = 5", true),
        new("Case_SearchedSameNullableColumnEverywhere", "IX_Nu", "CASE WHEN @i = 1 THEN Nu WHEN @i = 2 THEN Nu ELSE Nu END = 5", true),
        new("Case_SimpleConstantInput", "IX_Ni", "CASE 1 WHEN 1 THEN Ni ELSE 0 END = 5", true),
        new("Case_SimpleVariableInputSameColumn", "IX_Ni", "CASE @i WHEN 1 THEN Ni ELSE Ni END = 5", true),
        new("Case_SearchedVariableConditionWithoutElse", "IX_Ni", "CASE WHEN @i = 1 THEN Ni END = 5", false),
        new("Case_SearchedConstantWithFunctionOnColumn", "IX_Ni", "CASE WHEN 1 = 1 THEN ABS(Ni) END = 5", false),
        new("Case_SearchedVariableBeforeConstant", "IX_Ni", "CASE WHEN @i = 1 THEN 3 WHEN 1 = 1 THEN Ni ELSE 0 END = 5", false),
        new("Case_SearchedElseArithmetic", "IX_Ni", "CASE WHEN @i = 1 THEN Ni ELSE Ni + 0 END = 5", false),
        new("Coalesce_SameColumnTwice", "IX_Ni", "COALESCE(Ni, Ni) = 5", true),
        new("Coalesce_SameNullableColumnThrice", "IX_Nu", "COALESCE(Nu, Nu, Nu) = 5", true),
        new("Coalesce_ColumnThenLiteral", "IX_Ni", "COALESCE(Ni, 0) = 5", false),
        new("Coalesce_TwoDifferentColumns", "IX_Ni", "COALESCE(Ni, Nu) = 5", false),
        new("Choose_LiteralIndexFirst", "IX_Ni", "CHOOSE(1, Ni, 0) = 5", true),
        new("Choose_LiteralIndexSecond", "IX_Ni", "CHOOSE(2, 0, Ni) = 5", true),
        new("Choose_LiteralIndexWithStringBranch", "IX_Ni", "CHOOSE(1, Ni, 'a') = 5", true),
        new("Choose_VariableIndexSameColumn", "IX_Ni", "CHOOSE(@i, Ni, Ni) = 5", false),
        new("Choose_VariableIndexOtherBranch", "IX_Ni", "CHOOSE(@i, Ni, 0) = 5", false),
        new("NullIf_NullSecond", "IX_Ni", "NULLIF(Ni, NULL) = 5", true),
        new("NullIf_NullSecondOnNullableColumn", "IX_Nu", "NULLIF(Nu, NULL) = 5", true),
        new("NullIf_NullSecondOnString", "IX_Vc", "NULLIF(Vc, NULL) = '5'", true),
        new("NullIf_LiteralSecond", "IX_Ni", "NULLIF(Ni, 0) = 5", false),
        new("NullIf_VariableSecond", "IX_Ni", "NULLIF(Ni, @i) = 5", false),
        new("Cast_IsNullOfNotNullColumnToWiderInteger", "IX_Ni", "CAST(ISNULL(Ni, 0) AS BIGINT) = 5", true),
        new("Cast_IsNullOfNotNullColumnToSameType", "IX_Ni", "CAST(ISNULL(Ni, 0) AS INT) = 5", true),
        new("Cast_ConstantIifToWiderInteger", "IX_Ni", "CAST(IIF(1 = 1, Ni, 0) AS BIGINT) = 5", true),
        new("Cast_IsNullOfNullableColumn", "IX_Nu", "CAST(ISNULL(Nu, 0) AS BIGINT) = 5", false),
        new("Cast_IsNullOfNotNullColumnToVarchar", "IX_Ni", "CAST(ISNULL(Ni, 0) AS VARCHAR(10)) = '5'", false),
        new("IsNull_NullableColumn", "IX_Nu", "ISNULL(Nu, 0) = 5", false),
    ];

    private static readonly Lazy<Task<HashSet<string>>> FlaggedProcedures = new(FlaggedProceduresAsync);

    public static TheoryData<string> CaseNames() => [.. Cases.Select(c => c.Name)];

    protected override string Ddl => FullDdl;

    private static string FullDdl => SchemaDdl + string.Concat(Cases.Select(ProcedureDdl));

    private static string SchemaDdl => """
        CREATE TABLE dbo.W (
            Id INT NOT NULL PRIMARY KEY, Ni INT NOT NULL, Nu INT NULL, Sm SMALLINT NOT NULL, Vc VARCHAR(10) NOT NULL);
        GO
        CREATE INDEX IX_Ni ON dbo.W (Ni);
        CREATE INDEX IX_Nu ON dbo.W (Nu);
        CREATE INDEX IX_Sm ON dbo.W (Sm);
        CREATE INDEX IX_Vc ON dbo.W (Vc);
        GO

        """;

    private static string ProcedureDdl(WrapperCase c) =>
        $"CREATE PROCEDURE dbo.{c.Name} @i INT AS SELECT Id FROM dbo.W WITH (FORCESEEK, INDEX({c.Index})) WHERE {c.Predicate};\nGO\n";

    private static async Task<HashSet<string>> FlaggedProceduresAsync()
    {
        var report = await EngineAuthoritativeScan.ScanAsync(FullDdl);
        return [.. report.FindingsByRuleId.Values.SelectMany(findings => findings).OfType<SargabilityFinding>().Select(f => f.SourcePath)];
    }

    [Theory]
    [MemberData(nameof(CaseNames))]
    public async Task ScannerReportsTheWrapperExactlyWhereTheEngineCannotSeekThroughIt(string name)
    {
        var wrapper = Cases.Single(c => c.Name == name);

        var engineError = await SqlErrorNumberAsync($"EXEC dbo.{name} @i = 1;");
        var flagged = (await FlaggedProcedures.Value).Contains($"dbo.{name}");

        Assert.Equal(wrapper.Seekable ? null : NoPlanBecauseOfHints, engineError);
        Assert.Equal(!wrapper.Seekable, flagged);
    }
}
