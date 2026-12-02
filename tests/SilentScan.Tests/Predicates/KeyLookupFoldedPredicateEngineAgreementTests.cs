using SilentScan.Core.Predicates;
using SilentScan.Tests.Support;

namespace SilentScan.Tests.Predicates;

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.IndexCoverageKeyLookupProneIndexRuleId)]
public sealed class KeyLookupFoldedPredicateEngineAgreementTests : OracleTestFixture
{
    private sealed record LookupCase(string Name, string Select, string Where, bool Lookup);

    private static readonly LookupCase[] Cases =
    [
        new("NotNullColumnIsNotNull", "Id", "A = 5 AND C IS NOT NULL", false),
        new("NotNullColumnNotIsNull", "Id", "A = 5 AND NOT (C IS NULL)", false),
        new("NotNullColumnParenthesized", "Id", "A = 5 AND (C IS NOT NULL)", false),
        new("NotNullColumnRepeated", "Id", "A = 5 AND C IS NOT NULL AND C IS NOT NULL", false),
        new("CheckedNullableColumn", "Id", "A = 5 AND G IS NOT NULL", false),
        new("NullableColumnIsNotNull", "Id", "A = 5 AND D IS NOT NULL", true),
        new("SelfComparison", "Id", "A = 5 AND C = C", true),
        new("RangeOnColumn", "Id", "A = 5 AND C > 0", true),
        new("NullTolerantDisjunction", "Id", "A = 5 AND (E > 0 OR E IS NULL)", true),
        new("AlsoSelected", "Id, C", "A = 5 AND C IS NOT NULL", true),
        new("AlsoCompared", "Id", "A = 5 AND C IS NOT NULL AND C > 0", true),
        new("NotNullComplementaryRanges", "Id", "A = 5 AND (C > 0 OR C <= 0)", false),
        new("NotNullEqualityOrInequality", "Id", "A = 5 AND (C = 1 OR C <> 1)", false),
        new("NotNullOverlappingRanges", "Id", "A = 5 AND (C > 0 OR C <= 1)", false),
        new("NotNullRangeOrIsNotNull", "Id", "A = 5 AND (C > 0 OR C IS NOT NULL)", false),
        new("NotNullRangesAroundAPoint", "Id", "A = 5 AND (C > 5 OR C < 5)", true),
        new("NullableComplementaryRanges", "Id", "A = 5 AND (D > 0 OR D <= 0)", true),
        new("NullableComplementaryRangesOrIsNull", "Id", "A = 5 AND (D > 0 OR D <= 0 OR D IS NULL)", false),
        new("ConstantTrueComparison", "Id", "A = 5 AND 1 = 1", false),
        new("CheckImpliedUpperBoundOnPermanentTable", "Id", "A = 5 AND K < 100", true),
        new("CheckImpliedBetweenOnPermanentTable", "Id", "A = 5 AND K BETWEEN 0 AND 99", true),
        new("CheckImpliedLowerBoundOnPermanentTable", "Id", "A = 5 AND K >= 0", true),
        new("CheckImpliedNotEqualOnPermanentTable", "Id", "A = 5 AND K <> 100", true),
        new("CheckNotImpliedLowerBound", "Id", "A = 5 AND K >= 1", true),
        new("CheckImpliedBoundOnNullableColumn", "Id", "A = 5 AND H < 100", true),
        new("ConstantFalseCaseBranch", "Id, CASE WHEN 1 = 0 THEN C END", "A = 5", false),
        new("ConstantFalseCaseBranchOnInequality", "Id, CASE WHEN 2 < 1 THEN C END", "A = 5", false),
        new("ConstantTrueCaseBranch", "Id, CASE WHEN 1 = 1 THEN C END", "A = 5", true),
        new("ConstantFalseCaseBranchWithElse", "Id, CASE WHEN 1 = 0 THEN C ELSE C END", "A = 5", true),
        new("ConstantFalseCaseBranchAlsoSelected", "Id, C, CASE WHEN 1 = 0 THEN C END", "A = 5", true),
        new("ColumnTestCaseBranch", "Id, CASE WHEN C IS NULL THEN D END", "A = 5", true),
    ];

    private static readonly Lazy<Task<HashSet<string>>> FlaggedProcedures = new(FlaggedProceduresAsync);

    public static TheoryData<string> CaseNames() => [.. Cases.Select(c => c.Name)];

    protected override string Ddl => FullDdl;

    private static string FullDdl => SchemaDdl + string.Concat(Cases.Select(ProcedureDdl));

    private static string SchemaDdl => """
        CREATE TABLE dbo.K (
            Id INT NOT NULL PRIMARY KEY, A INT NOT NULL, C INT NOT NULL, D INT NULL, E INT NULL,
            G INT NULL CONSTRAINT CK_G CHECK (G IS NOT NULL),
            K INT NOT NULL CONSTRAINT CK_K CHECK (K BETWEEN 0 AND 99),
            H INT NULL CONSTRAINT CK_H CHECK (H BETWEEN 0 AND 99), Pad CHAR(100) NOT NULL DEFAULT 'x');
        GO
        INSERT INTO dbo.K (Id, A, C, D, E, G, K, H)
        SELECT TOP (30000) ROW_NUMBER() OVER (ORDER BY (SELECT 1)), ROW_NUMBER() OVER (ORDER BY (SELECT 1)) % 1000, 5, 5, 5, 5, 5, 5
        FROM sys.all_columns a CROSS JOIN sys.all_columns b;
        GO
        CREATE INDEX IX_A ON dbo.K (A);
        GO

        """;

    private static string ProcedureDdl(LookupCase c) =>
        $"CREATE PROCEDURE dbo.P_{c.Name} AS SELECT {c.Select} FROM dbo.K WHERE {c.Where};\nGO\n";

    private static async Task<HashSet<string>> FlaggedProceduresAsync()
    {
        var report = await EngineAuthoritativeScan.ScanAsync(FullDdl);
        return [.. report.FindingsByRuleId.Values.SelectMany(findings => findings).OfType<IndexCoverageFinding>()
            .Where(f => f.Kind == IndexCoverageFindingKind.KeyLookupProneIndex).Select(f => f.SourcePath)];
    }

    [Theory]
    [MemberData(nameof(CaseNames))]
    public async Task ScannerReportsKeyLookupExactlyWhereTheEnginePlanHasOne(string name)
    {
        var match = Cases.Single(c => c.Name == name);

        var plan = await PlanInSessionAsync(string.Empty, $"SELECT {match.Select} FROM dbo.K WHERE {match.Where};");
        var lookupInPlan = plan.ToString().Contains("Lookup=\"1\"", StringComparison.Ordinal);
        var flagged = (await FlaggedProcedures.Value).Contains($"dbo.P_{name}");

        Assert.Equal(match.Lookup, lookupInPlan);
        Assert.Equal(match.Lookup, lookupInPlan);
        Assert.Equal(match.Lookup, flagged);
    }
}
