using SilentScan.Core.Predicates;
using SilentScan.Tests.Support;

namespace SilentScan.Tests.Predicates;

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.FilteredIndexParameterMismatchRuleId)]
public sealed class FilteredIndexLiteralRestatementEngineAgreementTests : OracleTestFixture
{
    private const int NoPlanBecauseOfHints = 8622;

    private const int DisabledIndexHint = 315;

    private const string DisabledIndexName = "IX_NumDisabled";

    private sealed record RestatementCase(string Name, string Column, string ParameterType, string ParameterValue, string Index, string Extra, bool IndexUsable)
    {
        public string Join { get; init; } = string.Empty;

        public bool Disabled => string.Equals(Index, DisabledIndexName, StringComparison.Ordinal);

        public int? ExpectedEngineError => (Disabled, IndexUsable) switch
        {
            (true, _) => DisabledIndexHint,
            (false, true) => null,
            (false, false) => NoPlanBecauseOfHints,
        };
    }

    private static readonly RestatementCase[] Cases =
    [
        new("Int_Parameter_Alone", "Num", "INT", "1", "IX_Num", "", false),
        new("Int_Equals", "Num", "INT", "1", "IX_Num", "AND Num = 1", true),
        new("Int_InSingle", "Num", "INT", "1", "IX_Num", "AND Num IN (1)", true),
        new("Int_InTwo", "Num", "INT", "1", "IX_Num", "AND Num IN (1, 2)", false),
        new("Int_NotInSingle", "Num", "INT", "1", "IX_Num", "AND Num NOT IN (1)", false),
        new("Int_BetweenSame", "Num", "INT", "1", "IX_Num", "AND Num BETWEEN 1 AND 1", true),
        new("Int_BetweenWider", "Num", "INT", "1", "IX_Num", "AND Num BETWEEN 1 AND 2", false),
        new("Int_RangePair", "Num", "INT", "1", "IX_Num", "AND Num >= 1 AND Num <= 1", true),
        new("Int_RangePairFlipped", "Num", "INT", "1", "IX_Num", "AND 1 <= Num AND 1 >= Num", true),
        new("Int_LowerBoundOnly", "Num", "INT", "1", "IX_Num", "AND Num >= 1", false),
        new("Int_RangeWider", "Num", "INT", "1", "IX_Num", "AND Num >= 1 AND Num <= 2", false),
        new("Int_RangeExclusiveLower", "Num", "INT", "1", "IX_Num", "AND Num > 0 AND Num <= 1", false),
        new("Int_RangeStrictUpper","Num", "INT", "1", "IX_Num", "AND Num >= 1 AND Num < 2", false),
        new("Int_EqualsDecimalSpelling", "Num", "INT", "1", "IX_Num", "AND Num = 1.0", true),
        new("Int_InDecimalSpelling", "Num", "INT", "1", "IX_Num", "AND Num IN (1.0)", true),
        new("Decimal_EqualsOtherScale", "Amt", "DECIMAL(10,2)", "1.5", "IX_Amt", "AND Amt = 1.50", true),
        new("Decimal_InOtherScale", "Amt", "DECIMAL(10,2)", "1.5", "IX_Amt", "AND Amt IN (1.500)", true),
        new("Decimal_BetweenOtherScale", "Amt", "DECIMAL(10,2)", "1.5", "IX_Amt", "AND Amt BETWEEN 1.50 AND 1.5", true),
        new("Decimal_OtherValue", "Amt", "DECIMAL(10,2)", "1.5", "IX_Amt", "AND Amt = 1.6", false),
        new("Float_EqualsOtherScale", "Fl", "FLOAT", "1.5", "IX_Fl", "AND Fl = 1.50", true),
        new("Float_RangePairOtherScale", "Fl", "FLOAT", "1.5", "IX_Fl", "AND Fl >= 1.50 AND Fl <= 1.5", true),
        new("Float_OtherValue", "Fl", "FLOAT", "1.5", "IX_Fl", "AND Fl = 1.6", false),
        new("CaseInsensitive_Parameter_Alone", "CodeCi", "VARCHAR(10)", "'A'", "IX_CodeCi", "", false),
        new("CaseInsensitive_SameCase", "CodeCi", "VARCHAR(10)", "'A'", "IX_CodeCi", "AND CodeCi = 'A'", true),
        new("CaseInsensitive_OtherCase", "CodeCi", "VARCHAR(10)", "'A'", "IX_CodeCi", "AND CodeCi = 'a'", true),
        new("CaseInsensitive_TrailingBlank", "CodeCi", "VARCHAR(10)", "'A'", "IX_CodeCi", "AND CodeCi = 'A '", true),
        new("CaseInsensitive_InOtherCase", "CodeCi", "VARCHAR(10)", "'A'", "IX_CodeCi", "AND CodeCi IN ('a')", true),
        new("CaseInsensitive_BetweenMixedCase", "CodeCi", "VARCHAR(10)", "'A'", "IX_CodeCi", "AND CodeCi BETWEEN 'a' AND 'A'", true),
        new("CaseInsensitive_RangePairOtherCase", "CodeCi", "VARCHAR(10)", "'A'", "IX_CodeCi", "AND CodeCi >= 'a' AND CodeCi <= 'a'", true),
        new("CaseInsensitive_OtherLetter", "CodeCi", "VARCHAR(10)", "'A'", "IX_CodeCi", "AND CodeCi = 'b'", false),
        new("CaseInsensitive_NationalLiteral", "CodeCi", "VARCHAR(10)", "'A'", "IX_CodeCi", "AND CodeCi = N'a'", false),
        new("CaseInsensitive_InTwo", "CodeCi", "VARCHAR(10)", "'A'", "IX_CodeCi", "AND CodeCi IN ('a', 'b')", false),
        new("CaseSensitive_SameCase", "CodeCs", "VARCHAR(10)", "'A'", "IX_CodeCs", "AND CodeCs = 'A'", true),
        new("CaseSensitive_TrailingBlank", "CodeCs", "VARCHAR(10)", "'A'", "IX_CodeCs", "AND CodeCs = 'A '", true),
        new("CaseSensitive_OtherCase", "CodeCs", "VARCHAR(10)", "'A'", "IX_CodeCs", "AND CodeCs = 'a'", false),
        new("CaseSensitive_InOtherCase", "CodeCs", "VARCHAR(10)", "'A'", "IX_CodeCs", "AND CodeCs IN ('a')", false),
        new("CaseSensitive_BetweenOtherCase", "CodeCs", "VARCHAR(10)", "'A'", "IX_CodeCs", "AND CodeCs BETWEEN 'a' AND 'a'", false),
        new("CaseSensitive_RangePairOtherCase", "CodeCs", "VARCHAR(10)", "'A'", "IX_CodeCs", "AND CodeCs >= 'a' AND CodeCs <= 'a'", false),
        new("Turkish_SameLetter", "CodeTr", "VARCHAR(10)", "'I'", "IX_CodeTrI", "AND CodeTr = 'I'", true),
        new("Turkish_DottedI", "CodeTr", "VARCHAR(10)", "'I'", "IX_CodeTrI", "AND CodeTr = 'i'", false),
        new("Turkish_OtherCaseOfAnotherLetter", "CodeTa", "VARCHAR(10)", "'A'", "IX_CodeTa", "AND CodeTa = 'a'", true),
        new("NationalCaseSensitive_National", "NameCs", "NVARCHAR(10)", "N'A'", "IX_NameCs", "AND NameCs = N'A'", true),
        new("NationalCaseSensitive_NonNational", "NameCs", "NVARCHAR(10)", "N'A'", "IX_NameCs", "AND NameCs = 'A'", true),
        new("NationalCaseSensitive_TrailingBlank", "NameCs", "NVARCHAR(10)", "N'A'", "IX_NameCs", "AND NameCs = N'A '", true),
        new("NationalCaseSensitive_OtherCase", "NameCs", "NVARCHAR(10)", "N'A'", "IX_NameCs", "AND NameCs = N'a'", false),
        new("NationalCaseInsensitive_OtherCase", "NameCi", "NVARCHAR(10)", "N'A'", "IX_NameCi", "AND NameCi = N'a'", true),
        new("NationalCaseInsensitive_NonNationalOtherCase", "NameCi", "NVARCHAR(10)", "N'A'", "IX_NameCi", "AND NameCi = 'a'", true),
        new("InnerJoin_OnRestates", "Num", "INT", "1", "IX_Num", "", true) { Join = "JOIN dbo.Pair AS q ON q.Id = dbo.Items.Id AND dbo.Items.Num = 1" },
        new("InnerJoin_OnRestatesInNestedAnd", "Num", "INT", "1", "IX_Num", "", true) { Join = "JOIN dbo.Pair AS q ON q.Id = dbo.Items.Id AND (dbo.Items.Num = 1 AND q.Id > 0)" },
        new("InnerJoin_OnOtherValue", "Num", "INT", "1", "IX_Num", "", false) { Join = "JOIN dbo.Pair AS q ON q.Id = dbo.Items.Id AND dbo.Items.Num = 2" },
        new("InnerJoin_OnRestatesUnderOr", "Num", "INT", "1", "IX_Num", "", false) { Join = "JOIN dbo.Pair AS q ON q.Id = dbo.Items.Id AND (dbo.Items.Num = 1 OR q.Id = 5)" },
        new("InnerJoin_WhereRestates", "Num", "INT", "1", "IX_Num", "AND Num = 1", true) { Join = "JOIN dbo.Pair AS q ON q.Id = dbo.Items.Id" },
        new("DisabledIndex_Parameter_Alone", "NumOff", "INT", "1", DisabledIndexName, "", false),
    ];

    private static readonly Lazy<Task<HashSet<string>>> FlaggedProcedures = new(FlaggedProceduresAsync);

    public static TheoryData<string> CaseNames() => [.. Cases.Select(c => c.Name)];

    protected override string Ddl => FullDdl;

    private static string FullDdl => SchemaDdl + string.Concat(Cases.Select(ProcedureDdl));

    private static string SchemaDdl => """
        CREATE TABLE dbo.Items (
            Id INT NOT NULL PRIMARY KEY, Owner INT NOT NULL, Num INT NOT NULL, NumOff INT NOT NULL, Amt DECIMAL(10,2) NOT NULL, Fl FLOAT NOT NULL,
            CodeCi VARCHAR(10) COLLATE Latin1_General_CI_AS NOT NULL, CodeCs VARCHAR(10) COLLATE Latin1_General_CS_AS NOT NULL,
            CodeTr VARCHAR(10) COLLATE Turkish_CI_AS NOT NULL, CodeTa VARCHAR(10) COLLATE Turkish_CI_AS NOT NULL,
            NameCs NVARCHAR(10) COLLATE Latin1_General_CS_AS NOT NULL, NameCi NVARCHAR(10) COLLATE Latin1_General_CI_AS NOT NULL);
        GO
        CREATE INDEX IX_Num ON dbo.Items (Owner) WHERE Num = 1;
        CREATE INDEX IX_Amt ON dbo.Items (Owner) WHERE Amt = 1.5;
        CREATE INDEX IX_Fl ON dbo.Items (Owner) WHERE Fl = 1.5;
        CREATE INDEX IX_CodeCi ON dbo.Items (Owner) WHERE CodeCi = 'A';
        CREATE INDEX IX_CodeCs ON dbo.Items (Owner) WHERE CodeCs = 'A';
        CREATE INDEX IX_CodeTrI ON dbo.Items (Owner) WHERE CodeTr = 'I';
        CREATE INDEX IX_CodeTa ON dbo.Items (Owner) WHERE CodeTa = 'A';
        CREATE INDEX IX_NameCs ON dbo.Items (Owner) WHERE NameCs = N'A';
        CREATE INDEX IX_NameCi ON dbo.Items (Owner) WHERE NameCi = N'A';
        CREATE INDEX IX_NumDisabled ON dbo.Items (Owner) WHERE NumOff = 1;
        ALTER INDEX IX_NumDisabled ON dbo.Items DISABLE;
        GO
        CREATE TABLE dbo.Pair (Id INT NOT NULL PRIMARY KEY);
        GO

        """;

    private static string ProcedureDdl(RestatementCase c) =>
        $"CREATE PROCEDURE dbo.{c.Name} @p {c.ParameterType} AS SELECT Owner FROM dbo.Items WITH (INDEX({c.Index})) {c.Join} WHERE {c.Column} = @p {c.Extra};\nGO\n";

    private static async Task<HashSet<string>> FlaggedProceduresAsync()
    {
        var report = await EngineAuthoritativeScan.ScanAsync(FullDdl);
        return [.. report.FindingsByRuleId.Values.SelectMany(findings => findings).OfType<FilteredIndexParameterMismatchFinding>().Select(f => f.SourcePath)];
    }

    [Theory]
    [MemberData(nameof(CaseNames))]
    public async Task ScannerReportsTheMismatchExactlyWhereTheEngineCannotUseTheFilteredIndex(string name)
    {
        var restatement = Cases.Single(c => c.Name == name);

        var engineError = await SqlErrorNumberAsync($"EXEC dbo.{name} @p = {restatement.ParameterValue};");
        var flagged = (await FlaggedProcedures.Value).Contains($"dbo.{name}");

        Assert.Equal(restatement.ExpectedEngineError, engineError);
        Assert.Equal(!restatement.IndexUsable && !restatement.Disabled, flagged);
    }
}
