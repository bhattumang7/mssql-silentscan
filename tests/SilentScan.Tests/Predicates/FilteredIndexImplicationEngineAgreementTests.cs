using System.Xml.Linq;
using SilentScan.Core.Predicates;
using SilentScan.Tests.Support;
using SilentScan.Verify;

namespace SilentScan.Tests.Predicates;

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.FilteredIndexParameterMismatchRuleId)]
public abstract class FilteredIndexImplicationEngineAgreementTests : OracleTestFixture
{
    private const int NoPlanBecauseOfHints = 8622;

    private sealed record ImplicationCase(
        string Name, string Filter, string Tail, string ParameterType, string ParameterValue, bool IndexUsable, bool Flagged, string? ViewPredicate = null);

    private static readonly ImplicationCase[] Cases =
    [
        new("Range_ParameterAlone", "Score > 990", "WHERE Score > @p", "INT", "995", false, true),
        new("Range_RestatedByTighterBound", "Score > 990", "WHERE Score > @p AND Score > 995", "INT", "995", true, false),
        new("Range_RestatedByInclusiveBoundAbove", "Score > 990", "WHERE Score > @p AND Score >= 991", "INT", "995", true, false),
        new("Range_InclusiveBoundAtTheEdge", "Score > 990", "WHERE Score > @p AND Score >= 990", "INT", "995", false, true),
        new("Range_RestatedByBetween", "Score > 990", "WHERE Score > @p AND Score BETWEEN 991 AND 999", "INT", "995", true, false),
        new("Range_RestatedByInList", "Score > 990", "WHERE Score > @p AND Score IN (995, 996)", "INT", "995", true, false),
        new("Range_InListReachesOutside", "Score > 990", "WHERE Score > @p AND Score IN (995, 5)", "INT", "995", false, true),
        new("Range_RestatedByEquality", "Score > 990", "WHERE Score > @p AND Score = 995", "INT", "995", true, false),
        new("Range_OrWithIsNull", "Score > 990", "WHERE Score > @p AND (Score > 995 OR Score IS NULL)", "INT", "995", true, false),
        new("Range_OrOfTwoBounds", "Score > 990", "WHERE Score > @p AND (Score > 995 OR Score > 998)", "INT", "995", true, false),
        new("Range_NotNullOnly", "Score > 990", "WHERE Score > @p AND Score IS NOT NULL", "INT", "995", false, true),
        new("Range_UnequalToAValue", "Score > 990", "WHERE Score > @p AND Score <> 5", "INT", "995", false, true),
        new("Range_OtherColumnRestated", "Score > 990", "WHERE Score > @p AND Other = 3", "INT", "995", false, true),
        new("Range_ParameterOnTheLeft", "Score > 990", "WHERE @p < Score", "INT", "995", false, true),
        new("Range_TwoSidedFilterParameterAlone", "Score >= 990 AND Score < 995", "WHERE Score >= @p", "INT", "991", false, true),
        new("Range_TwoSidedFilterRestated", "Score >= 990 AND Score < 995", "WHERE Score >= @p AND Score BETWEEN 991 AND 994", "INT", "991", true, false),
        new("Range_TwoSidedFilterRestatedPastTheEnd", "Score >= 990 AND Score < 995", "WHERE Score >= @p AND Score BETWEEN 991 AND 995", "INT", "991", false, true),
        new("Range_UpperBoundFilterRestated", "Score <= 5", "WHERE Score <= @p AND Score < 5", "INT", "3", true, false),
        new("Range_UpperBoundFilterNotRestated", "Score <= 5", "WHERE Score <= @p AND Score < 6", "INT", "3", false, true),
        new("List_ParameterAlone", "Tag IN ('A', 'B')", "WHERE Tag = @p", "VARCHAR(10)", "'A'", false, true),
        new("List_RestatedByEquality", "Tag IN ('A', 'B')", "WHERE Tag = @p AND Tag = 'A'", "VARCHAR(10)", "'A'", true, false),
        new("List_RestatedByCaseVariant", "Tag IN ('A', 'B')", "WHERE Tag = @p AND Tag = 'a'", "VARCHAR(10)", "'A'", true, false),
        new("List_RestatedBySameList", "Tag IN ('A', 'B')", "WHERE Tag = @p AND Tag IN ('A', 'B')", "VARCHAR(10)", "'A'", true, false),
        new("List_RestatedByReorderedList", "Tag IN ('A', 'B')", "WHERE Tag = @p AND Tag IN ('B', 'A', 'b')", "VARCHAR(10)", "'A'", true, false),
        new("List_RestatedByOr", "Tag IN ('A', 'B')", "WHERE Tag = @p AND (Tag = 'B' OR Tag = 'A')", "VARCHAR(10)", "'A'", true, false),
        new("List_RestatedByListReachingOutside", "Tag IN ('A', 'B')", "WHERE Tag = @p AND Tag IN ('A', 'C')", "VARCHAR(10)", "'A'", false, true),
        new("List_ParameterInsideTheList", "Tag IN ('A', 'B')", "WHERE Tag IN (@p)", "VARCHAR(10)", "'A'", false, true),
        new("Unequal_ParameterAlone", "Num <> 0", "WHERE Num = @p", "INT", "1", false, true),
        new("Unequal_RestatedByLowerBound", "Num <> 0", "WHERE Num = @p AND Num > 0", "INT", "1", true, false),
        new("Unequal_RestatedByOtherValue", "Num <> 0", "WHERE Num = @p AND Num = 5", "INT", "1", true, false),
        new("Unequal_RestatedByInclusiveBound", "Num <> 0", "WHERE Num = @p AND Num >= 0", "INT", "1", false, true),
        new("Unequal_RestatedByInList", "Num <> 0", "WHERE Num = @p AND Num IN (1, 2)", "INT", "1", true, false),
        new("Unequal_RestatedByInListContainingTheValue", "Num <> 0", "WHERE Num = @p AND Num IN (0, 1)", "INT", "1", false, true),
        new("Unequal_RestatedByInequality", "Num <> 0", "WHERE Num = @p AND Num <> 0", "INT", "1", true, false),
        new("Unequal_RestatedByTwoRanges", "Num <> 0", "WHERE Num = @p AND (Num < 0 OR Num > 0)", "INT", "1", true, false),
        new("Unequal_ParameterIsAnInequality", "Num <> 0", "WHERE Num <> @p", "INT", "1", false, true),
        new("NotNull_EqualsParameter", "Opt IS NOT NULL", "WHERE Opt = @p", "INT", "500", true, false),
        new("NotNull_GreaterThanParameter", "Opt IS NOT NULL", "WHERE Opt > @p", "INT", "500", true, false),
        new("NotNull_UnequalToParameter", "Opt IS NOT NULL", "WHERE Opt <> @p", "INT", "500", true, false),
        new("NotNull_InListWithParameter", "Opt IS NOT NULL", "WHERE Opt IN (@p, 2)", "INT", "500", true, false),
        new("NotNull_BetweenParameterAndLiteral", "Opt IS NOT NULL", "WHERE Opt BETWEEN @p AND 9", "INT", "500", true, false),
        new("NotNull_OrWithIsNull", "Opt IS NOT NULL", "WHERE Opt = @p OR Opt IS NULL", "INT", "500", false, true),
        new("NotNull_OrAcrossColumns", "Opt IS NOT NULL", "WHERE Opt = @p OR Other = 1", "INT", "500", false, false),
        new("Null_FilterIsNullAgainstParameterComparison", "Opt IS NULL", "WHERE Opt > @p", "INT", "500", false, false),
        new("Null_FilterWithConjunctRestated", "Opt IS NULL AND Status = 1", "WHERE Opt IS NULL AND Status = @p", "INT", "1", false, true),
        new("Null_FilterWithEverythingRestated", "Opt IS NULL AND Status = 1", "WHERE Opt IS NULL AND Status = @p AND Status = 1", "INT", "1", true, false),
        new("Null_FilterNullColumnUnconstrained", "Opt IS NULL AND Status = 1", "WHERE Status = @p", "INT", "1", false, false),
        new("Null_FilterNullColumnTestedNotNull", "Opt IS NULL AND Status = 1", "WHERE Opt IS NOT NULL AND Status = @p", "INT", "1", false, false),
        new("Conjunction_OtherConjunctRestated", "Status = 1 AND Opt IS NOT NULL", "WHERE Status = @p AND Opt = 3", "INT", "1", false, true),
        new("Conjunction_BothRestated", "Status = 1 AND Opt IS NOT NULL", "WHERE Status = @p AND Status = 1 AND Opt > 0", "INT", "1", true, false),
        new("Conjunction_ParameterOnTheNotNullColumn", "Status = 1 AND Opt IS NOT NULL", "WHERE Opt = @p AND Status = 1", "INT", "500", true, false),
        new("Conjunction_OtherColumnUnconstrained", "Status = 1 AND Opt IS NOT NULL", "WHERE Status = @p", "INT", "1", false, false),
        new("Conjunction_TwoParameters", "Status = 1 AND Opt IS NOT NULL", "WHERE Status = @p AND Opt = @p", "INT", "1", false, true),
        new("Conjunction_RestatedInAJoinCondition", "Status = 1", "JOIN dbo.Peers AS o ON o.Id = i.Id AND i.Status = 1 WHERE i.Status = @p", "INT", "1", true, false),
        new("Conjunction_RestatedInAWhereWithAJoin", "Status = 1", "JOIN dbo.Peers AS o ON o.Id = i.Id WHERE i.Status = @p AND i.Status = 1", "INT", "1", true, false),
        new("Conjunction_JoinWithoutRestatement", "Status = 1", "JOIN dbo.Peers AS o ON o.Id = i.Id WHERE i.Status = @p", "INT", "1", false, true),
        new("Conjunction_RestatedOnAnotherInstanceOfTheTable", "Status = 1", "JOIN dbo.Items AS j ON j.Id = i.Id AND j.Status = 1 WHERE i.Status = @p", "INT", "1", false, true),
        new("Conjunction_RestatedInsideAnOrWithAnotherColumn", "Status = 1", "WHERE Status = @p AND (Status = 1 OR Other = 2)", "INT", "1", false, true),
        new("Conjunction_ParameterInsideAnOrWithAnotherColumn", "Status = 1", "WHERE (Status = @p OR Other = 2) AND Status = 1", "INT", "1", true, false),
        new("Conjunction_OnlyAnOrAcrossColumnsRestates", "Status = 1", "WHERE Status = @p AND (Status = 1 OR Other = 2) AND Other = 5", "INT", "1", false, true),
        new("Conjunction_RestatedThroughAView", "Num = 1", "WHERE Num = @p", "INT", "1", true, false, "Num = 1"),
        new("Conjunction_ViewWithoutRestatement", "Num = 1", "WHERE Num = @p", "INT", "1", false, false, "Other = 1"),
        new("Conjunction_RestatedInALeftJoinCondition", "Status = 1", "LEFT JOIN dbo.Peers AS o ON o.Id = i.Id AND i.Status = 1 WHERE i.Status = @p", "INT", "1", false, false),
        new("Type_DecimalRestatedByIntegerLiteral", "Amt > 1.5", "WHERE Amt > @p AND Amt >= 2", "DECIMAL(10,2)", "2", true, false),
        new("Type_DecimalRestatedAtTheEdge", "Amt > 1.5", "WHERE Amt > @p AND Amt >= 1.50", "DECIMAL(10,2)", "2", false, true),
        new("Type_DecimalRestatedByTighterBound", "Amt > 1.5", "WHERE Amt > @p AND Amt > 1.6", "DECIMAL(10,2)", "2", true, false),
        new("Type_FloatRestatedByInteger", "Fl >= 1.5", "WHERE Fl >= @p AND Fl = 2", "FLOAT", "2", true, false),
        new("Type_FloatRestatedAtTheEdge", "Fl >= 1.5", "WHERE Fl >= @p AND Fl > 1.5", "FLOAT", "2", true, false),
        new("Type_TinyintRestated", "Small = 1", "WHERE Small = @p AND Small = 1", "TINYINT", "1", true, false),
        new("Type_TinyintOtherValue", "Small = 1", "WHERE Small = @p AND Small = 2", "TINYINT", "1", false, true),
        new("Type_BigintRestated", "Big = 1", "WHERE Big = @p AND Big = 1", "BIGINT", "1", true, false),
        new("Type_BigintOtherValue", "Big = 1", "WHERE Big = @p AND Big = 5000000000", "BIGINT", "1", false, true),
        new("Type_IntColumnAgainstOutOfRangeLiteral", "Num = 1", "WHERE Num = @p AND Num = 5000000000", "INT", "1", false, false),
        new("Type_IntColumnAgainstFractionalLiteral", "Num = 1", "WHERE Num = @p AND Num = 1.5", "INT", "1", false, false),
        new("Type_IntColumnAgainstStringLiteral", "Num = 1", "WHERE Num = @p AND Num = '1'", "INT", "1", true, false),
        new("Type_DateRestatedByIdenticalText", "Dt >= '2020-01-01'", "WHERE Dt >= @p AND Dt >= '2020-01-01'", "DATE", "'2020-06-01'", true, false),
        new("Type_DateRestatedByImpliedLaterDate", "Dt >= '2020-01-01'", "WHERE Dt >= @p AND Dt >= '2020-06-01'", "DATE", "'2020-06-01'", true, false),
        new("Type_DateRestatedByEarlierDate", "Dt >= '2020-01-01'", "WHERE Dt >= @p AND Dt >= '2019-01-01'", "DATE", "'2020-06-01'", false, false),
        new("Null_QueryComparesToNullLiteral", "Opt IS NOT NULL", "WHERE Opt = @p AND Opt = NULL", "INT", "500", true, false),
        new("Null_InListWithNullElement", "Score > 990", "WHERE Score > @p AND Score IN (995, NULL)", "INT", "995", true, false),
    ];

    private static readonly Lazy<Task<HashSet<string>>> FlaggedCases = new(FlaggedCasesAsync);

    public static TheoryData<string> CaseNames() => [.. Cases.Select(c => c.Name)];

    protected override string Ddl => SchemaDdl + string.Concat(Cases.Select(CaseDdl));

    private static string SchemaDdl => TableDdl("Items") + "CREATE TABLE dbo.Peers (Id INT NOT NULL PRIMARY KEY);\nGO\n";

    private static string TableDdl(string table) =>
        $"""
        CREATE TABLE dbo.{table} (
            Id INT NOT NULL PRIMARY KEY, Owner INT NOT NULL, Status INT NOT NULL, Num INT NOT NULL, Score INT NULL, Opt INT NULL, Other INT NOT NULL,
            Amt DECIMAL(10,2) NOT NULL, Fl FLOAT NOT NULL, Small TINYINT NOT NULL, Big BIGINT NOT NULL,
            Tag VARCHAR(10) COLLATE Latin1_General_CI_AS NOT NULL, Dt DATE NOT NULL);
        GO

        """;

    private static string IndexName(ImplicationCase c) => "IX_" + c.Name;

    private static string Source(ImplicationCase c, string table, string viewSuffix) => c.ViewPredicate is null ? table : "dbo.V_" + c.Name + viewSuffix;

    private static string CaseDdl(ImplicationCase c) =>
        $"CREATE INDEX {IndexName(c)} ON dbo.Items (Owner) WHERE {c.Filter};\nGO\n"
        + TableDdl("Plan_" + c.Name)
        + $"CREATE INDEX {IndexName(c)} ON dbo.Plan_{c.Name} (Owner) WHERE {c.Filter};\nGO\n"
        + (c.ViewPredicate is null ? string.Empty : ViewDdl(c))
        + Procedure(c, c.Name, "dbo.Items", $" WITH (INDEX({IndexName(c)}))", string.Empty)
        + Procedure(c, c.Name + "_Plan", "dbo.Plan_" + c.Name, string.Empty, "_Plain");

    private static string ViewDdl(ImplicationCase c) =>
        $"CREATE VIEW dbo.V_{c.Name} AS SELECT Id, Owner, Status, Num, Other FROM dbo.Items WITH (INDEX({IndexName(c)})) WHERE {c.ViewPredicate};\nGO\n"
        + $"CREATE VIEW dbo.V_{c.Name}_Plain AS SELECT Id, Owner, Status, Num, Other FROM dbo.Plan_{c.Name} WHERE {c.ViewPredicate};\nGO\n";

    private static string Procedure(ImplicationCase c, string procedure, string table, string hint, string viewSuffix) =>
        $"CREATE PROCEDURE dbo.{procedure} @p {c.ParameterType} AS SELECT i.Owner FROM {Source(c, table, viewSuffix)} AS i{(c.ViewPredicate is null ? hint : string.Empty)} {c.Tail.Replace("dbo.Items", table, StringComparison.Ordinal)};\nGO\n";

    private static async Task<HashSet<string>> FlaggedCasesAsync()
    {
        var ddl = SchemaDdl + string.Concat(Cases.Select(CaseDdl));
        var report = await EngineAuthoritativeScan.ScanAsync(ddl);
        return
        [
            .. report.FindingsByRuleId.Values.SelectMany(findings => findings).OfType<FilteredIndexParameterMismatchFinding>()
                .Where(f => f.SourcePath.StartsWith("dbo.", StringComparison.OrdinalIgnoreCase) && f.IndexName is not null
                    && f.SourcePath.Equals("dbo." + f.IndexName["IX_".Length..], StringComparison.OrdinalIgnoreCase))
                .Select(f => f.IndexName!),
        ];
    }

    private static HashSet<string> UnmatchedIndexes(string planXml) =>
        XDocument.Parse(planXml).Descendants().Where(e => e.Name.LocalName == "UnmatchedIndexes")
            .SelectMany(e => e.Descendants().Where(d => d.Name.LocalName == "Object"))
            .Select(o => ((string?)o.Attribute("Index"))?.Trim('[', ']'))
            .OfType<string>()
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

    [Theory]
    [MemberData(nameof(CaseNames))]
    public async Task TheEngineMatchesTheFilteredIndexExactlyWhereTheScannerExpectsAndTheScannerFlagsOnlyWhatAParameterBlocks(string name)
    {
        var implication = Cases.Single(c => c.Name == name);

        var engineError = await SqlErrorNumberAsync($"EXEC dbo.{name} @p = {implication.ParameterValue};");
        var flagged = (await FlaggedCases.Value).Contains(IndexName(implication));

        Assert.Equal(implication.IndexUsable ? null : NoPlanBecauseOfHints, engineError);
        Assert.Equal(implication.Flagged, flagged);
    }

    [Theory]
    [MemberData(nameof(CaseNames))]
    public async Task ThePlanWarnsThatTheIndexWasNotMatchedExactlyWhenTheEngineCannotUseIt(string name)
    {
        var implication = Cases.Single(c => c.Name == name);

        var plan = await CaptureActualPlanAsync($"EXEC dbo.{name}_Plan @p = {implication.ParameterValue};");

        var at = plan.IndexOf("Unmatched", StringComparison.Ordinal);
        Assert.True(
            !implication.IndexUsable == UnmatchedIndexes(plan).Contains(IndexName(implication)),
            at < 0 ? "no warning; " + plan[..Math.Min(plan.Length, 1500)] : plan.Substring(at, Math.Min(600, plan.Length - at)));
    }
}

public sealed class FilteredIndexImplicationEngineAgreementOnTheOlderEngineTests : FilteredIndexImplicationEngineAgreementTests
{
}

public sealed class FilteredIndexImplicationEngineAgreementOnTheLatestEngineTests : FilteredIndexImplicationEngineAgreementTests
{
    protected override SqlServerOptions Options => SqlServerOptions.LocalDockerLatest;
}
