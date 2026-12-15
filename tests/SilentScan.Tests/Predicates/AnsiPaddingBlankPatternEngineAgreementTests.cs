using Microsoft.Data.SqlClient;
using SilentScan.Core.Predicates;

namespace SilentScan.Tests.Predicates;

public sealed class AnsiPaddingBlankPatternFixture : ScannedDatabaseFixture
{
    protected override string Script => string.Concat(
        """
        SET ANSI_PADDING OFF;
        CREATE TABLE dbo.Pad (V VARCHAR(10) NULL, C CHAR(5) NULL);
        GO
        SET ANSI_PADDING ON;
        INSERT INTO dbo.Pad (V, C) VALUES ('   ', '   '), (' ', ' '), ('', ''), ('abc  ', 'abc  '), ('a b ', 'a b '), ('x', 'x');
        GO

        """,
        string.Concat(AnsiPaddingBlankPatternEngineAgreementTests.Cases.SelectMany(c => AnsiPaddingBlankPatternEngineAgreementTests.Columns.Select(column =>
            $"CREATE PROCEDURE dbo.{AnsiPaddingBlankPatternEngineAgreementTests.Procedure(c, column)} AS SELECT COUNT(*) FROM dbo.Pad WHERE {column} LIKE '{c.Pattern}';\nGO\n"))));
}

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.AnsiPaddingMismatchRuleId)]
public sealed class AnsiPaddingBlankPatternEngineAgreementTests(AnsiPaddingBlankPatternFixture fixture) : IClassFixture<AnsiPaddingBlankPatternFixture>
{
    internal sealed record PatternCase(string Name, string Pattern, bool EngineMatches);

    internal static readonly PatternCase[] Cases =
    [
        new("OneBlank", " ", true),
        new("PercentThenOneBlank", "% ", true),
        new("TwoPercentsThenOneBlank", "%% ", true),
        new("TwoBlanks", "  ", false),
        new("ThreeBlanks", "   ", false),
        new("PercentThenTwoBlanks", "%  ", false),
        new("BlankPercentBlank", " % ", false),
        new("LetterThenBlank", "a ", false),
        new("LetterBlankLetterBlank", "a b ", false),
        new("UnderscoreThenBlank", "_ ", false),
        new("PercentLetterBlank", "%b ", false),
        new("TrailingBlanksAfterLetters", "abc  ", false),
        new("TrailingBlankAfterLetters", "abc ", false),
    ];

    internal static readonly string[] Columns = ["V", "C"];

    internal static string Procedure(PatternCase c, string column) => $"Case_{c.Name}_{column}";

    public static TheoryData<string> CaseNames() => [.. Cases.Select(c => c.Name)];

    [Theory]
    [MemberData(nameof(CaseNames))]
    public async Task ScannerReportsATrailingBlankPatternOnlyWhereTheEngineMatchesNoStoredValue(string name)
    {
        var patternCase = Cases.Single(c => c.Name == name);
        Assert.Equal(2, fixture.Servers.Count);

        foreach (var server in fixture.Servers)
        {
            await using var connection = server.Connect();
            await connection.OpenAsync();
            foreach (var column in Columns)
            {
                await using var command = new SqlCommand($"EXEC dbo.{Procedure(patternCase, column)};", connection);
                var matched = (int)(await command.ExecuteScalarAsync())!;
                Assert.True(patternCase.EngineMatches == matched > 0, $"{name} on {server.Label} column {column}: engine matched {matched} row(s).");

                var findings = server.Report.FindingsByRuleId.Values.SelectMany(f => f).OfType<AnsiPaddingMismatchFinding>()
                    .Count(f => ScannedDatabaseFixture.NamesProcedure(f.SourcePath, Procedure(patternCase, column)));
                Assert.True(!patternCase.EngineMatches == findings > 0, $"{name} on {server.Label} column {column}: the scanner reported {findings} finding(s).");
            }
        }
    }
}
