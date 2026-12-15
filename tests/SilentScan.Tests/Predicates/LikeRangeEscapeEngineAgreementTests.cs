using Microsoft.Data.SqlClient;
using SilentScan.Core.Predicates;

namespace SilentScan.Tests.Predicates;

public sealed class LikeRangeEscapeFixture : ScannedDatabaseFixture
{
    protected override string Script => string.Concat(LikeRangeEscapeEngineAgreementTests.Cases.Select(c =>
        $"CREATE PROCEDURE dbo.{c.Procedure} @s {c.Type} AS BEGIN {c.Declare} SELECT CASE WHEN {c.Predicate(c.Collation)} THEN 1 ELSE 0 END; END\nGO\n"));
}

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.WriteLossLikeRangeRuleId)]
public sealed class LikeRangeEscapeEngineAgreementTests(LikeRangeEscapeFixture fixture) : IClassFixture<LikeRangeEscapeFixture>
{
    private const string Binary = "Latin1_General_BIN2";

    private const string Windows = "Latin1_General_CI_AS";

    private const string WindowsCaseSensitive = "Latin1_General_CS_AS";

    private const string SqlCaseSensitive = "SQL_Latin1_General_CP1_CS_AS";

    private const string Superscript = "NCHAR(178)";

    private const string Accented = "NCHAR(233)";

    internal sealed record Probe(string Value, bool Matches)
    {
        public bool HoldsAnOtherCharacter => Value.Contains("178", StringComparison.Ordinal) || Value.Contains("233", StringComparison.Ordinal) || Value.EndsWith("'B'", StringComparison.Ordinal);
    }

    internal sealed record LikeCase(
        string Name, string Template, bool OtherCharactersTakePart, Probe[] Probes,
        string Collation = Windows, string Type = "NVARCHAR(20)", string Declare = "", bool? Reported = null, string? ContrastTemplate = null)
    {
        public string Procedure => "Case_" + Name;

        public bool ExpectReported => Reported ?? OtherCharactersTakePart;

        public string Predicate(string collation) => Applied(Template, collation);

        public string Contrast(string collation) => Applied(ContrastTemplate ?? Template, collation);

        private static string Applied(string template, string collation) => template.Replace("$S", "@s COLLATE " + collation, StringComparison.Ordinal);
    }

    internal static readonly LikeCase[] Cases =
    [
        new("PlainDigitRange", "$S LIKE '[0-9]'", true, [new(Superscript, true), new("N'5'", true), new("N'a'", false)]),
        new("EscapedBracket", "$S LIKE '![0-9]' ESCAPE '!'", false, [new(Superscript, false), new("N'5'", false), new("N'[0-9]'", true)]),
        new("EscapedEscapeThenLiveBracket", "$S LIKE '!![0-9]' ESCAPE '!'", true, [new("N'!' + NCHAR(178)", true), new("N'!5'", true), new("N'![0-9]'", false)]),
        new("EscapedEscapeThenEscapedBracket", "$S LIKE '!!![0-9]' ESCAPE '!'", false, [new("N'!' + NCHAR(178)", false), new("N'!5'", false), new("N'![0-9]'", true)]),
        new("LiteralBracketThenLiveRange", "$S LIKE '![0-9][0-9]' ESCAPE '!'", true, [new("N'[0-9]' + NCHAR(178)", true), new("N'[0-9]5'", true)]),
        new("EscapedBracketBetweenWildcards", "$S LIKE '%![0-9]%' ESCAPE '!'", false, [new(Superscript, false), new("N'x[0-9]y'", true)]),
        new("EscapedBracketUnderNotLike", "$S NOT LIKE '![0-9]' ESCAPE '!'", false, [new(Superscript, true), new("N'[0-9]'", false)]),
        new("EscapedNegatedBracket", "$S LIKE '![^0-9]' ESCAPE '!'", false, [new(Superscript, false), new("N'[^0-9]'", true)]),
        new("NegatedRangeWithAnUnusedEscape", "$S LIKE '[^0-9]' ESCAPE '!'", true, [new(Superscript, false), new("N'a'", true)]),
        new("CaretEscapeTurnsTheRangeIntoThreeCharacters", "$S LIKE '[^0-9]' ESCAPE '^'", false, [new(Superscript, false), new("N'5'", false), new("N'-'", true), new("N'0'", true)]),
        new("OnlyEscapedSetMembersBeforeAnEscapedLowerBound", "$S LIKE '[^[^0-9]' ESCAPE '^'", false, [new(Superscript, false), new("N'5'", false), new("N'['", true), new("N'-'", true)]),
        new("PlainSetMemberBeforeAnEscapedLowerBound", "$S LIKE '[x[^0-9]' ESCAPE '^'", true, [new(Superscript, true), new("N'['", true)]),
        new("CaretEscapeBesideALiveRange","$S LIKE '[0-9]' ESCAPE '^'", true, [new(Superscript, true)]),
        new("DashEscape", "$S LIKE '[0-9]' ESCAPE '-'", false, [new(Superscript, false), new("N'5'", false), new("N'9'", true)]),
        new("OpeningBracketAsEscape", "$S LIKE '[0-9]' ESCAPE '['", false, [new(Superscript, false), new("N'0-9]'", true)]),
        new("LowerBoundAsEscape", "$S LIKE '[0-9]' ESCAPE '0'", false, [new(Superscript, false), new("N'5'", false), new("N'-'", true)]),
        new("UpperBoundAsEscape", "$S LIKE '[0-9]' ESCAPE '9'", false, [new(Superscript, false), new("N'5'", false)]),
        new("ClosingBracketAsEscape", "$S LIKE '[0-9]' ESCAPE ']'", false, [new(Superscript, false), new("N'5'", false)]),
        new("LiveRangeInASetThatHoldsAnEscapedBracket", "$S LIKE '[a![0-9]' ESCAPE '!'", true, [new(Superscript, true), new("N'['", true)]),
        new("EscapedBracketAsTheFirstSetMember", "$S LIKE '[![0-9]' ESCAPE '!'", true, [new(Superscript, true), new("N'['", true)]),
        new("LiveRangeBeforeAnUnclosedSet", "$S LIKE '[0-9][x' ESCAPE '!'", true, [new("NCHAR(178) + N'x'", true), new("N'5x'", true)]),
        new("UnclosedRangeAfterAnEscapedBracket", "$S LIKE '![[0-9' ESCAPE '!'", true, [new("N'[' + NCHAR(178)", true), new("N'[5'", true)]),
        new("UnclosedRange", "$S LIKE '[0-9'", true, [new(Superscript, true), new("N'5'", true), new("N'a'", false)]),
        new("UnclosedNegatedRange", "$S LIKE '[^0-9'", true, [new(Superscript, false), new("N'a'", true)], ContrastTemplate: "$S LIKE '[^0-9]'"),
        new("UnclosedRangeUnderAWindowsVarchar", "$S LIKE '[0-9'", true, [new("CHAR(178)", true), new("'5'", true)], Type: "VARCHAR(20)"),
        new("UnclosedRangeUnderASqlCollationUnicode", "$S LIKE '[a-z'", true, [new("N'B'", true), new("N'b'", true)], SqlCaseSensitive),
        new("UnclosedRangeUnderASqlCollationVarchar", "$S LIKE '[a-z'", false, [new("'B'", false), new("'b'", false)], SqlCaseSensitive, "VARCHAR(20)"),
        new("UnclosedRangeAfterAClosedOneUnderASqlCollationVarchar", "$S LIKE '[a-z][a-z'", false, [new("'Bb'", false), new("'bb'", false)], SqlCaseSensitive, "VARCHAR(20)"),
        new("TrailingOpeningBracket", "$S LIKE '[0-9]['", false, [new(Superscript, false), new("N'5'", false), new("N'5['", false)]),
        new("EmptySetBesideARange", "$S LIKE '[0-9][]'", false, [new(Superscript, false), new("N'5'", false), new("N'5[]'", false)]),
        new("EmptySetBeforeARange", "$S LIKE '%[]%[0-9]'", false, [new(Superscript, false), new("N'5'", false), new("N'[]5'", false)]),
        new("RangeBesideAnotherSetMember", "$S LIKE '[0-9.]'", true, [new(Superscript, true), new("N'.'", true), new("N'a'", false)]),
        new("NegatedRangesOfDigitsAndLetters", "$S NOT LIKE '%[^a-zA-Z0-9]%'", true, [new(Superscript, true), new("N'!'", false)]),
        new("BothLetterCasesUnderACaseSensitiveCollation", "$S LIKE '[a-zA-Z]'", true, [new("N'B'", true), new("N'1'", false), new(Accented, true)], WindowsCaseSensitive),
        new("OneLetterCaseBesideADigitUnderACaseSensitiveCollation", "$S LIKE '[a-z_]'", true, [new("N'B'", true), new("N'_'", true)], WindowsCaseSensitive),
        new("SqlCollationVarcharDigitRange", "$S LIKE '[0-9]'", false, [new("CHAR(178)", false), new("'5'", true)], SqlCaseSensitive, "VARCHAR(20)"),
        new("SqlCollationVarcharNationalDigitPattern", "$S LIKE N'[0-9]'", true, [new("CHAR(178)", true), new("'5'", true)], SqlCaseSensitive, "VARCHAR(20)"),
        new("SqlCollationVarcharNationalDigitEscape", "$S LIKE '[0-9]' ESCAPE N'!'", true, [new("CHAR(178)", true)], SqlCaseSensitive, "VARCHAR(20)"),
        new("SqlCollationVarcharNationalPositionPattern", "PATINDEX(N'%[^0-9]%', $S) = 0", true, [new("CHAR(178)", true), new("'a'", false)], SqlCaseSensitive, "VARCHAR(20)"),
        new("SqlCollationVarcharUnclosedNationalPattern", "$S LIKE N'[0-9'", true, [new("CHAR(178)", true), new("'5'", true)], SqlCaseSensitive, "VARCHAR(20)"),
        new("EscapedUpperBoundStillMakesARange", "$S LIKE '[0-!9]' ESCAPE '!'", true, [new(Superscript, true), new("N'5'", true), new("N'a'", false)]),
        new("DigitSubRange", "$S LIKE '[1-9]'", true, [new(Superscript, true), new("N'5'", true), new("N'0'", false)]),
        new("DigitSubRangeUnderAUtf8Varchar", "$S LIKE '[1-9]'", true, [new(Superscript, true), new("N'5'", true)], "Latin1_General_100_CI_AS_SC_UTF8", "VARCHAR(20)"),
        new("DigitSubRangeUnderAWindowsVarchar", "$S LIKE '[4-5]'", false, [new("CHAR(178)", false), new("CHAR(189)", false), new("'5'", true)], Type: "VARCHAR(20)"),
        new("DigitRangeUnderACentralEuropeanVarchar", "$S LIKE '[0-9]'", false, [new("CHAR(176)", false), new("'a'", false), new("'5'", true)], "Polish_CI_AS", "VARCHAR(20)"),
        new("NationalDigitRangeUnderACentralEuropeanVarchar", "$S LIKE N'[0-9]'", false, [new("CHAR(176)", false), new("'a'", false), new("'5'", true)], "Polish_CI_AS", "VARCHAR(20)"),
        new("DigitRangeUnderACyrillicVarchar", "$S LIKE '[0-9]'", false, [new("CHAR(176)", false), new("'a'", false), new("'5'", true)], "Cyrillic_General_CI_AS", "VARCHAR(20)"),
        new("DigitRangeUnderACentralEuropeanUnicodeValue", "$S LIKE '[0-9]'", true, [new(Superscript, true), new("N'5'", true)], "Polish_CI_AS"),
        new("LetterRangeUnderACaseSensitiveEbcdicVarchar", "$S LIKE '[a-z]'", false, [new("'B'", false), new("'b'", true)], "SQL_EBCDIC037_CP1_CS_AS", "VARCHAR(20)"),
        new("KnownLimitRangeBesideAListedNonAsciiMember", "$S LIKE N'[0-9é]'", true, [new(Superscript, true), new("N'5'", true)], Reported: false),
        new("ConstantVariableEscapeThatIsTheBracket","$S LIKE '[0-9]' ESCAPE @e", false, [new(Superscript, false), new("N'0-9]'", true)], Declare: "DECLARE @e CHAR(1) = '[';"),
        new("ConstantNationalVariableEscapeOverASqlCollationVarchar", "$S LIKE '[0-9]' ESCAPE @e", true, [new("CHAR(178)", true)], SqlCaseSensitive, "VARCHAR(20)", "DECLARE @e NCHAR(1) = N'~';"),
        new("KnownLimitReassignedVariableEscape", "$S LIKE '[0-9]' ESCAPE @e", true, [new(Superscript, true)], Declare: "DECLARE @e CHAR(1) = '['; SET @e = '~';", Reported: false),
        new("EscapeAtTheEndOfThePattern", "$S LIKE '[0-9]!' ESCAPE '!'", false, [new(Superscript, false), new("N'5'", false)]),
        new("NationalPatternAndEscape", "$S LIKE N'[0-9]' ESCAPE N'!'", true, [new(Superscript, true)]),
        new("NationalPatternEscapedBracket", "$S LIKE N'![0-9]' ESCAPE N'!'", false, [new(Superscript, false), new("N'[0-9]'", true)]),
        new("VarcharEscapedBracket", "$S LIKE '![0-9]' ESCAPE '!'", false, [new("CHAR(178)", false), new("'[0-9]'", true)], Type: "VARCHAR(20)"),
        new("VarcharLiveRange", "$S LIKE '[0-9]' ESCAPE '!'", true, [new("CHAR(178)", true)], Type: "VARCHAR(20)"),
        new("OdbcEscapeClause", "$S LIKE '![0-9]' {escape '!'}", false, [new(Superscript, false), new("N'[0-9]'", true)]),
        new("VariableEscapeOverALiteralBracket", "$S LIKE '![0-9]' ESCAPE @e", false, [new(Superscript, false), new("N'[0-9]'", true)], Declare: "DECLARE @e CHAR(1) = '!';"),
        new("ConstantVariableEscapeBesideALiveRange", "$S LIKE '[0-9]' ESCAPE @e", true, [new(Superscript, true)], Declare: "DECLARE @e CHAR(1) = '~';"),
        new("CaseSensitiveLetterRange", "$S LIKE '[a-z]' ESCAPE '!'", true, [new("N'B'", true)], WindowsCaseSensitive),
        new("CaseSensitiveEscapedLetterBracket", "$S LIKE '![a-z]' ESCAPE '!'", false, [new("N'B'", false), new("N'[a-z]'", true)], WindowsCaseSensitive),
        new("CaseSensitiveCaretEscapeOnUnicode", "$S LIKE '[^a-z]' ESCAPE '^'", false, [new("N'B'", false), new("N'-'", true)], WindowsCaseSensitive),
        new("SqlCollationUnicodeCaretEscape", "$S LIKE '[^a-z]' ESCAPE '^'", false, [new("N'B'", false), new("N'-'", true)], SqlCaseSensitive),
        new("SqlCollationVarcharCaretEscapeKeepsTheRange", "$S LIKE '[^a-z]' ESCAPE '^'", true, [new("'B'", true), new("'-'", false)], SqlCaseSensitive, "VARCHAR(20)"),
        new("SqlCollationVarcharNationalPatternCaretEscape", "$S LIKE N'[^a-z]' ESCAPE '^'", false, [new("'B'", false), new("'-'", true)], SqlCaseSensitive, "VARCHAR(20)"),
        new("SqlCollationVarcharNationalCaretEscape", "$S LIKE '[^a-z]' ESCAPE N'^'", false, [new("'B'", false), new("'-'", true)], SqlCaseSensitive, "VARCHAR(20)"),
        new("WindowsVarcharCaretEscape", "$S LIKE '[^a-z]' ESCAPE '^'", false, [new("'B'", false), new("'-'", true)], WindowsCaseSensitive, "VARCHAR(20)"),
        new("LetterRangeUnderACaseInsensitiveCollation", "$S LIKE '[a-z]'", true, [new(Accented, true), new("N'B'", true), new("N'1'", false)]),
        new("LetterRangeUnderAnAccentInsensitiveCollation", "$S LIKE '[a-z]'", true, [new(Accented, true), new("N'B'", true)], "Latin1_General_CI_AI", Reported: false),
        new("LetterRangeUnderACaseSensitiveAccentInsensitiveCollation", "$S LIKE '[a-z]'", true, [new(Accented, true)], "Latin1_General_CS_AI", Reported: true),
        new("LetterRangeUnderACollationThatSortsAccentsApart", "$S LIKE '[a-z]'", false, [new(Accented, false)], "Romansh_100_CI_AS"),
        new("LetterRangeUnderASqlCaseInsensitiveUnicode", "$S LIKE '[a-z]'", true, [new(Accented, true)], "SQL_Latin1_General_CP1_CI_AS"),
        new("LetterRangeUnderASqlCaseInsensitiveVarchar", "$S LIKE '[a-z]'", true, [new("CHAR(233)", true), new("'B'", true)], "SQL_Latin1_General_CP1_CI_AS", "VARCHAR(20)"),
        new("LetterRangeUnderACaseInsensitiveVarchar", "$S LIKE '[a-z]'", true, [new("CHAR(233)", true), new("'B'", true)], Windows, "VARCHAR(20)"),
        new("PartialLetterRange", "$S LIKE '[a-f]'", true, [new(Accented, true), new("N'B'", true)], Reported: false),
        new("PositionSearchHasNoEscape", "PATINDEX('%[^0-9]%', $S) = 0", true, [new(Superscript, true), new("N'a'", false)]),
    ];

    public static TheoryData<string> CaseNames()
    {
        var data = new TheoryData<string>();
        foreach (var likeCase in Cases)
        {
            data.Add(likeCase.Name);
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(CaseNames))]
    public async Task ScannerReportsTheRangeOnlyWhereTheEngineMatchesItAsARangeOnBothServers(string name)
    {
        var likeCase = Cases.Single(c => c.Name == name);
        Assert.Equal(2, fixture.Servers.Count);

        foreach (var server in fixture.Servers)
        {
            await using var connection = server.Connect();
            await connection.OpenAsync();
            var differs = false;
            foreach (var probe in likeCase.Probes)
            {
                var actual = await MatchAsync(connection, $"DECLARE @p {likeCase.Type} = {probe.Value}; EXEC dbo.{likeCase.Procedure} @p;");
                Assert.True(probe.Matches == actual, $"{name} on {server.Label}: {probe.Value} matched={actual}, expected {probe.Matches}.");
                var binary = await MatchAsync(connection, $"DECLARE @s {likeCase.Type} = {probe.Value}; {likeCase.Declare} SELECT CASE WHEN {likeCase.Contrast(Binary)} THEN 1 ELSE 0 END;");
                differs |= probe.HoldsAnOtherCharacter && actual != binary;
            }

            Assert.True(
                likeCase.OtherCharactersTakePart == differs,
                $"{name} on {server.Label}: an other-character probe differs from the binary comparison={differs}, expected {likeCase.OtherCharactersTakePart}.");
        }

        foreach (var server in fixture.Servers)
        {
            var findings = server.Report.FindingsByRuleId.Values.SelectMany(f => f).OfType<WriteLossFinding>()
                .Where(f => f.Kind == WriteLossKind.LikeRangeMatchesBeyondAscii && ScannedDatabaseFixture.NamesProcedure(f.SourcePath, likeCase.Procedure))
                .ToList();
            Assert.True(
                likeCase.ExpectReported == findings.Count > 0,
                $"{name}: the scanner reported {findings.Count} range finding(s), expected reported={likeCase.ExpectReported}.");
            var published = ScannedDatabaseFixture.PublishedLocations(server.Report, id => id == FindingRuleIds.WriteLossLikeRangeRuleId);
            Assert.Equal(likeCase.ExpectReported, published.Any(m => ScannedDatabaseFixture.NamesProcedure(m, likeCase.Procedure)));
        }
    }

    [Theory]
    [InlineData("Latin1_General_CI_AS", "[0-9]", true)]
    [InlineData("Latin1_General_CI_AS", "[1-2]", true)]
    [InlineData("Latin1_General_CI_AS", "[4-5]", false)]
    [InlineData("Greek_CI_AS", "[0-9]", true)]
    [InlineData("Thai_CI_AS", "[0-9]", true)]
    [InlineData("Japanese_CI_AS", "[0-9]", true)]
    [InlineData("Polish_CI_AS", "[0-9]", false)]
    [InlineData("Cyrillic_General_CI_AS", "[0-9]", false)]
    [InlineData("SQL_Latin1_General_CP1_CI_AS", "[0-9]", false)]
    public async Task EveryCharacterOfTheCodePageShowsWhetherADigitRangeTakesInOtherCharactersOnBothServers(string collation, string range, bool takesOthers)
    {
        var sql = "SET NOCOUNT ON; WITH n AS (SELECT TOP (65535) ROW_NUMBER() OVER (ORDER BY (SELECT 1)) AS c FROM sys.all_objects a CROSS JOIN sys.all_objects b) "
            + $"SELECT CASE WHEN EXISTS (SELECT 1 FROM n CROSS APPLY (SELECT CAST(NCHAR(n.c) COLLATE {collation} AS VARCHAR(8)) AS v) x "
            + "WHERE n.c NOT BETWEEN 48 AND 57 AND n.c NOT BETWEEN 55296 AND 57343 "
            + $"AND CONVERT(NVARCHAR(8), x.v) COLLATE Latin1_General_BIN2 = NCHAR(n.c) COLLATE Latin1_General_BIN2 AND x.v LIKE '{range}') THEN 1 ELSE 0 END;";

        foreach (var server in fixture.Servers)
        {
            await using var connection = server.Connect();
            await connection.OpenAsync();
            Assert.True(takesOthers == await MatchAsync(connection, sql), $"{collation} {range} on {server.Label}, expected other characters={takesOthers}.");
        }
    }

    private static async Task<bool> MatchAsync(SqlConnection connection, string sql)
    {
        await using var command = new SqlCommand(sql, connection);
        return (int)(await command.ExecuteScalarAsync())! == 1;
    }
}
