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

    private sealed record MatchCase(string Name, string Index, string Predicate, bool Seekable);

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
    ];

    private static readonly Lazy<Task<HashSet<string>>> FlaggedProcedures = new(FlaggedProceduresAsync);

    public static TheoryData<string> CaseNames() => [.. Cases.Select(c => c.Name)];

    protected override string Ddl => FullDdl;

    private static string FullDdl => SchemaDdl + string.Concat(Cases.Select(ProcedureDdl));

    private static string SchemaDdl => """
        CREATE TABLE dbo.K (
            Id INT NOT NULL PRIMARY KEY, A INT NOT NULL, B INT NOT NULL, An INT NULL, N DECIMAL(10,2) NOT NULL,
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
            CNe AS CASE WHEN A <> 1 THEN A ELSE 1000001 END);
        GO
        CREATE INDEX IX_A ON dbo.K (A);
        CREATE INDEX IX_B ON dbo.K (B);
        CREATE INDEX IX_An ON dbo.K (An);
        CREATE INDEX IX_N ON dbo.K (N);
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
        GO

        """;

    private static string ProcedureDdl(MatchCase c) =>
        $"CREATE PROCEDURE dbo.{c.Name} AS SELECT Id FROM dbo.K WITH (FORCESEEK, INDEX({c.Index})) WHERE {c.Predicate};\nGO\n";

    private static async Task<HashSet<string>> FlaggedProceduresAsync()
    {
        var report = await EngineAuthoritativeScan.ScanAsync(FullDdl);
        return [.. report.FindingsByRuleId.Values.SelectMany(findings => findings).OfType<SargabilityFinding>().Select(f => f.SourcePath)];
    }

    [Theory]
    [MemberData(nameof(CaseNames))]
    public async Task ScannerReportsThePredicateExactlyWhereTheEngineDoesNotMatchTheIndexedComputedColumn(string name)
    {
        var match = Cases.Single(c => c.Name == name);

        var engineError = await SqlErrorNumberAsync($"EXEC dbo.{name};");
        var flagged = (await FlaggedProcedures.Value).Contains($"dbo.{name}");

        Assert.Equal(match.Seekable ? null : NoPlanBecauseOfHints, engineError);
        Assert.Equal(!match.Seekable, flagged);
    }
}
