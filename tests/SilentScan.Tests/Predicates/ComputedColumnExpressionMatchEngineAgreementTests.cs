using SilentScan.Core.Predicates;
using SilentScan.Tests.Support;

namespace SilentScan.Tests.Predicates;

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.Tier1FunctionWrappedColumnRuleId)]
[Trait("Rule", FindingRuleIds.Tier1CastOrConvertOnColumnRuleId)]
[Trait("Rule", FindingRuleIds.Tier1ColumnArithmeticRuleId)]
public sealed class ComputedColumnExpressionMatchEngineAgreementTests : OracleTestFixture
{
    private const int NoPlanBecauseOfHints = 8622;

    private sealed record MatchCase(string Name, string Index, string Predicate, bool Seekable, string Parameters = "", string Table = "dbo.K");

    private static readonly MatchCase[] Cases =
    [
        new("Cast_AsCast", "IX_CCast", "CAST(A AS BIGINT) = 5", true),
        new("Cast_AsConvert", "IX_CCast", "CONVERT(BIGINT, A) = 5", true),
        new("Cast_AsConvertStyleZero", "IX_CCast", "CONVERT(BIGINT, A, 0) = 5", true),
        new("Iif_AsIif", "IX_CIif", "IIF(A > 1, A, 0) = 5", true),
        new("Iif_AsSearchedCase", "IX_CIif", "CASE WHEN A > 1 THEN A ELSE 0 END = 5", true),
        new("Iif_OtherElse", "IX_CIif", "IIF(A > 1, A, 1) = 5", false),
        new("Iif_OtherOperator", "IX_CIif", "IIF(A >= 1, A, 0) = 5", false),
        new("Iif_SwappedComparison", "IX_CIif", "IIF(1 < A, A, 0) = 5", false),
        new("SearchedCase_SameOrderWithoutElse", "IX_CSearched", "CASE WHEN A = 1 THEN 10 WHEN A = 2 THEN 20 END = 10", true),
        new("SearchedCase_AsSimpleCaseWithElseNull", "IX_CSearched", "CASE A WHEN 1 THEN 10 WHEN 2 THEN 20 ELSE NULL END = 10", true),
        new("SearchedCase_SwappedWhens", "IX_CSearched", "CASE WHEN A = 2 THEN 20 WHEN A = 1 THEN 10 END = 10", false),
        new("SimpleCase_AsSimpleCase", "IX_CSimple", "CASE A WHEN 1 THEN 1000004 ELSE A END = 7", true),
        new("SimpleCase_AsSearchedCase", "IX_CSimple", "CASE WHEN A = 1 THEN 1000004 ELSE A END = 7", true),
        new("SimpleCase_OtherResult", "IX_CSimple", "CASE A WHEN 1 THEN 1000005 ELSE A END = 7", false),
        new("Coalesce_Same", "IX_CCoalesce", "COALESCE(An, 0) = 5", true),
        new("Coalesce_OtherDefault", "IX_CCoalesce", "COALESCE(An, 1) = 5", false),
        new("NullIf_Same", "IX_CNullIf", "NULLIF(An, 0) = 5", true),
        new("NullIf_OtherValue", "IX_CNullIf", "NULLIF(An, 1) = 5", false),
        new("Negation_Same", "IX_CNeg", "-A = -5", true),
        new("Negation_Parenthesized", "IX_CNeg", "-(A) = -5", true),
        new("Negation_AsSubtraction", "IX_CNeg", "0 - A = -5", false),
        new("DecimalLiteral_Same", "IX_CDec", "N * 1.5 = 7.5", true),
        new("DecimalLiteral_OtherScale", "IX_CDec", "N * 1.50 = 7.5", false),
        new("DecimalLiteral_SwappedOperands", "IX_CDec", "1.5 * N = 7.5", false),
        new("IsNull_Same", "IX_CIsNull", "CASE WHEN An IS NULL THEN 0 ELSE An END = 5", true),
        new("IsNull_AsIsNotNullWithSwappedBranches", "IX_CIsNull", "IIF(An IS NOT NULL, An, 0) = 5", false),
        new("And_Same", "IX_CAnd", "IIF(A > 1 AND B < 5, A, -A) = -7", true),
        new("And_AsSearchedCase", "IX_CAnd", "CASE WHEN A > 1 AND B < 5 THEN A ELSE -A END = -7", true),
        new("NotEqual_BangForm", "IX_CNe", "CASE WHEN A != 1 THEN A ELSE 1000001 END = 7", true),
        new("NotEqual_AngleForm", "IX_CNe", "IIF(A <> 1, A, 1000001) = 7", true),
        new("NotEqual_Equality", "IX_CNe", "IIF(A = 1, A, 1000001) = 7", false),
        new("And_SwappedOperands", "IX_CAnd", "IIF(B < 5 AND A > 1, A, -A) = -7", true),
        new("Equality_SwappedSides", "IX_CSearched", "CASE WHEN 1 = A THEN 10 WHEN 2 = A THEN 20 END = 10", true),
        new("Comparison_NegatedOpposite", "IX_CLe", "IIF(NOT A > 1, A, 0) = 5", true),
        new("Left_AsLeft", "IX_CLeft", "LEFT(S, 3) = 'ABC'", true),
        new("Left_AsSubstring", "IX_CLeft", "SUBSTRING(S, 1, 3) = 'ABC'", true),
        new("Substring_AsSubstring", "IX_SubOnly", "SUBSTRING(S, 1, 3) = 'ABC'", true, Table: "dbo.SubOnly"),
        new("Substring_AsLeft", "IX_SubOnly", "LEFT(S, 3) = 'ABC'", true, Table: "dbo.SubOnly"),
        new("Substring_OtherLength", "IX_SubOnly", "SUBSTRING(S, 1, 4) = 'ABCD'", false, Table: "dbo.SubOnly"),
        new("Rescue_Equality", "IX_CUp", "UPPER(S) = 'AB'", true),
        new("Rescue_Range", "IX_CUp", "UPPER(S) > 'AB'", true),
        new("Rescue_Between", "IX_CUp", "UPPER(S) BETWEEN 'AB' AND 'AC'", true),
        new("Rescue_NotEqual", "IX_CUp", "UPPER(S) <> 'AB'", true),
        new("Rescue_LikeLiteralPrefix", "IX_CUp", "UPPER(S) LIKE 'AB%'", true),
        new("Rescue_LikeVariable", "IX_CUp", "UPPER(S) LIKE @p", true, "@p VARCHAR(10) = 'AB%'"),
        new("Rescue_NotLike", "IX_CUp", "UPPER(S) NOT LIKE 'AB%'", false),
        new("Rescue_LikeUnderNot", "IX_CUp", "NOT UPPER(S) LIKE 'AB%'", false),
        new("Rescue_NotBetween", "IX_CUp", "UPPER(S) NOT BETWEEN 'AB' AND 'AC'", true),
        new("Rescue_NotIn", "IX_CUp", "UPPER(S) NOT IN ('AB', 'CD')", true),
        new("Rescue_Negated", "IX_CUp", "NOT UPPER(S) = 'AB'", true),
        new("Rescue_InList", "IX_CUp", "UPPER(S) IN ('AB', 'CD')", true),
        new("Rescue_OrOfEqualities", "IX_CUp", "UPPER(S) = 'AB' OR UPPER(S) = 'CD'", true),
        new("And_ThreeOperandsReordered", "IX_CAnd3", "IIF(B < 5 AND A < 100 AND A > 1, A, -A) = -7", true),
        new("And_ThreeOperandsRegrouped", "IX_CAnd3", "IIF(A > 1 AND (B < 5 AND A < 100), A, -A) = -7", true),
        new("Or_SwappedOperands", "IX_COr", "IIF(B < 5 OR A > 1, A, -A) = -7", false),
        new("Or_Same", "IX_COr", "IIF(A > 1 OR B < 5, A, -A) = -7", true),
        new("NotEqual_SwappedSides", "IX_CNe", "IIF(1 <> A, A, 1000001) = 7", false),
        new("NotEqual_NegatedEquality", "IX_CNe", "IIF(NOT A = 1, A, 1000001) = 7", true),
        new("Comparison_NegatedGreaterOrEqual", "IX_CLt", "IIF(NOT A >= 1, A, 0) = 5", true),
        new("Comparison_ReversedLess", "IX_CLt", "IIF(1 > A, A, 0) = 5", false),
        new("DeMorgan_Pushed", "IX_CAnd", "IIF(NOT (A <= 1 OR B >= 5), A, -A) = -7", true),
        new("DeMorgan_PushedOrder", "IX_CAnd", "IIF(NOT (B >= 5 OR A <= 1), A, -A) = -7", true),
        new("IsNull_NegatedIsNotNull", "IX_CIsNull", "CASE WHEN NOT An IS NOT NULL THEN 0 ELSE An END = 5", true),
        new("Substring_FromSecond", "IX_CSub2", "SUBSTRING(S, 2, 3) = 'ABC'", true),
        new("Right_AsRight", "IX_CRight", "RIGHT(S, 3) = 'ABC'", true),
        new("Right_InList", "IX_CRight", "RIGHT(S, 3) IN ('ABC', 'ABD')", true),
        new("Right_OtherLength", "IX_CRight", "RIGHT(S, 4) = 'ABCD'", false),
        new("Left_InList", "IX_CLeft", "LEFT(S, 3) IN ('ABC', 'ABD')", true),
        new("Rescue_InSingle", "IX_CUp", "UPPER(S) IN ('AB')", true),
        new("Rescue_EqualityVariable", "IX_CUp", "UPPER(S) = @p", true, "@p VARCHAR(10) = 'AB'"),
        new("Collate_SameInPredicate", "IX_CUpCs", "UPPER(S COLLATE Latin1_General_CS_AS) = 'AB'", true, Table: "dbo.CsOnly"),
        new("Collate_MissingInPredicate", "IX_CUpCs", "UPPER(S) = 'AB'", false, Table: "dbo.CsOnly"),
        new("Collate_OtherInPredicate", "IX_CUpCs", "UPPER(S COLLATE Latin1_General_CI_AS) = 'AB'", false, Table: "dbo.CsOnly"),
        new("Concat_SameLiteral", "IX_CCat", "S + 'x' = 'abx'", true),
        new("Concat_NationalLiteral", "IX_CCat", "S + N'x' = N'abx'", false),
    ];

    private static readonly Lazy<Task<Dictionary<string, string>>> FlaggedProcedures = new(FlaggedProceduresAsync);

    public static TheoryData<string> CaseNames() => [.. Cases.Select(c => c.Name)];

    protected override string Ddl => FullDdl;

    private static string FullDdl => SchemaDdl + string.Concat(Cases.Select(ProcedureDdl));

    private static string SchemaDdl => """
        CREATE TABLE dbo.K (
            Id INT NOT NULL PRIMARY KEY, A INT NOT NULL, B INT NOT NULL, An INT NULL, N DECIMAL(10,2) NOT NULL, S VARCHAR(20) NOT NULL,
            CCast AS CAST(A AS BIGINT),
            CIif AS IIF(A > 1, A, 0),
            CSearched AS CASE WHEN A = 1 THEN 10 WHEN A = 2 THEN 20 END,
            CSimple AS CASE A WHEN 1 THEN 1000004 ELSE A END,
            CCoalesce AS COALESCE(An, 0),
            CNullIf AS NULLIF(An, 0),
            CNeg AS -A,
            CDec AS N * 1.5,
            CIsNull AS CASE WHEN An IS NULL THEN 0 ELSE An END,
            CAnd AS CASE WHEN A > 1 AND B < 5 THEN A ELSE -A END,
            CNe AS CASE WHEN A <> 1 THEN A ELSE 1000001 END,
            CLe AS IIF(A <= 1, A, 0),
            CLt AS IIF(A < 1, A, 0),
            CAnd3 AS CASE WHEN A > 1 AND B < 5 AND A < 100 THEN A ELSE -A END,
            COr AS CASE WHEN A > 1 OR B < 5 THEN A ELSE -A END,
            CSub2 AS SUBSTRING(S, 2, 3),
            CLeft AS LEFT(S, 3),
            CRight AS RIGHT(S, 3),
            CUp AS UPPER(S),
            CCat AS S + 'x');
        GO
        CREATE INDEX IX_A ON dbo.K (A);
        CREATE INDEX IX_B ON dbo.K (B);
        CREATE INDEX IX_An ON dbo.K (An);
        CREATE INDEX IX_N ON dbo.K (N);
        CREATE INDEX IX_S ON dbo.K (S);
        CREATE INDEX IX_CCast ON dbo.K (CCast);
        CREATE INDEX IX_CIif ON dbo.K (CIif);
        CREATE INDEX IX_CSearched ON dbo.K (CSearched);
        CREATE INDEX IX_CSimple ON dbo.K (CSimple);
        CREATE INDEX IX_CCoalesce ON dbo.K (CCoalesce);
        CREATE INDEX IX_CNullIf ON dbo.K (CNullIf);
        CREATE INDEX IX_CNeg ON dbo.K (CNeg);
        CREATE INDEX IX_CDec ON dbo.K (CDec);
        CREATE INDEX IX_CIsNull ON dbo.K (CIsNull);
        CREATE INDEX IX_CAnd ON dbo.K (CAnd);
        CREATE INDEX IX_CNe ON dbo.K (CNe);
        CREATE INDEX IX_CLe ON dbo.K (CLe);
        CREATE INDEX IX_CLt ON dbo.K (CLt);
        CREATE INDEX IX_CAnd3 ON dbo.K (CAnd3);
        CREATE INDEX IX_COr ON dbo.K (COr);
        CREATE INDEX IX_CSub2 ON dbo.K (CSub2);
        CREATE INDEX IX_CRight ON dbo.K (CRight);
        CREATE INDEX IX_CLeft ON dbo.K (CLeft);
        CREATE INDEX IX_CUp ON dbo.K (CUp);
        CREATE INDEX IX_CCat ON dbo.K (CCat);
        GO
        CREATE TABLE dbo.CsOnly (Id INT NOT NULL PRIMARY KEY, S VARCHAR(20) NOT NULL, CUpCs AS UPPER(S COLLATE Latin1_General_CS_AS));
        GO
        CREATE INDEX IX_CUpCs ON dbo.CsOnly (CUpCs);
        CREATE INDEX IX_CsOnly_S ON dbo.CsOnly (S);
        GO
        CREATE TABLE dbo.SubOnly (Id INT NOT NULL PRIMARY KEY, S VARCHAR(20) NOT NULL, CSub AS SUBSTRING(S, 1, 3));
        GO
        CREATE INDEX IX_SubOnly ON dbo.SubOnly (CSub);
        CREATE INDEX IX_SubOnly_S ON dbo.SubOnly (S);
        GO

        """;

    private static string ProcedureDdl(MatchCase c) =>
        $"CREATE PROCEDURE dbo.{c.Name}{(c.Parameters.Length > 0 ? " " + c.Parameters : string.Empty)} AS SELECT Id FROM {c.Table} WITH (FORCESEEK, INDEX({c.Index})) WHERE {c.Predicate};\nGO\n";

    private static async Task<Dictionary<string, string>> FlaggedProceduresAsync()
    {
        var report = await EngineAuthoritativeScan.ScanAsync(FullDdl);
        return report.FindingsByRuleId.Values.SelectMany(findings => findings).OfType<SargabilityFinding>()
            .GroupBy(f => f.SourcePath)
            .ToDictionary(group => group.Key, group => string.Join("; ", group.Select(f => $"{f.Kind} on {f.ColumnName}: {f.PredicateFragmentText}")));
    }

    [Theory]
    [MemberData(nameof(CaseNames))]
    public async Task ScannerReportsThePredicateExactlyWhereTheEngineDoesNotMatchTheIndexedComputedColumn(string name)
    {
        var match = Cases.Single(c => c.Name == name);

        var engineError = await SqlErrorNumberAsync($"EXEC dbo.{name};");
        var findings = (await FlaggedProcedures.Value).GetValueOrDefault($"dbo.{name}");

        Assert.Equal(match.Seekable ? null : NoPlanBecauseOfHints, engineError);
        Assert.True(!match.Seekable == (findings is not null), $"{match.Predicate}: findings {findings ?? "none"}");
    }
}
