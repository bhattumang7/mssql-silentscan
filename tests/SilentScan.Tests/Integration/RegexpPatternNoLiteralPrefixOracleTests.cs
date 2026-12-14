using Microsoft.Data.SqlClient;
using SilentScan.Core.Catalog;
using SilentScan.Core.Diagnostics;
using SilentScan.Core.Lineage;
using SilentScan.Core.Parsing;
using SilentScan.Core.Predicates;
using SilentScan.Verify;
using SilentScan.Verify.Deployment;
using SilentScan.Verify.Oracle;

namespace SilentScan.Tests.Integration;

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.Tier1RegexpPatternNoLiteralPrefixRuleId)]
public sealed class RegexpPatternNoLiteralPrefixOracleTests : IAsyncLifetime
{
    private static readonly SqlServerOptions Options = SqlServerOptions.LocalDockerLatest;

    private readonly string _databaseName = $"{nameof(RegexpPatternNoLiteralPrefixOracleTests)}_{Guid.NewGuid():N}";
    private readonly Tier1Verifier _verifier = new(Options);
    private DatabaseCatalog _catalog = null!;

    private const string Ddl = """
        ALTER DATABASE CURRENT SET COMPATIBILITY_LEVEL = 170;
        GO
        CREATE TABLE dbo.Users (DisplayName NVARCHAR(40) NOT NULL);
        GO
        CREATE INDEX IX_Users_DisplayName ON dbo.Users(DisplayName);
        GO
        CREATE TABLE dbo.Codes
        (
            WindowsCode VARCHAR(40) COLLATE Latin1_General_100_CI_AS NOT NULL,
            SqlCode     VARCHAR(40) COLLATE SQL_Latin1_General_CP1_CI_AS NOT NULL,
            BinaryCode  VARCHAR(40) COLLATE Latin1_General_100_BIN2 NOT NULL,
            UnicodeCode NVARCHAR(40) COLLATE Latin1_General_100_CI_AS NOT NULL
        );
        GO
        CREATE INDEX IX_Codes_WindowsCode ON dbo.Codes(WindowsCode);
        CREATE INDEX IX_Codes_SqlCode ON dbo.Codes(SqlCode);
        CREATE INDEX IX_Codes_BinaryCode ON dbo.Codes(BinaryCode);
        CREATE INDEX IX_Codes_UnicodeCode ON dbo.Codes(UnicodeCode);
        GO
        """;

    private const int NoPlanUnderTheHintsError = 8622;

    private static readonly string[] CodeColumns = ["WindowsCode", "SqlCode", "BinaryCode", "UnicodeCode"];

    private static IReadOnlyList<string> ComposedPatterns()
    {
        string[] atoms = ["a", "[b]", "[cd]", "[^e]", "[-]", @"\."];
        string[] quantifiers = ["", "?", "*", "+", "{0}", "{2}"];
        string[] others = [".", "|x", "$", "(x)", @"\d"];
        string[] items = [.. atoms.SelectMany(atom => quantifiers.Select(quantifier => atom + quantifier)), .. others];
        return [.. items.Select(item => "^" + item), .. items.SelectMany(first => items.Select(second => "^" + first + second)), .. RepeatAndNestingPatterns];
    }

    private static readonly string[] RepeatAndNestingPatterns =
    [
        "^a{6}", "^a{7}", "^a{9}", "^a{100}", "^a{3000000000}", "^a{1}", "^a{5}", "^ab{6}", "^ab{7}", "^ab{8}", "^abc{20}", "^a{2,100}", "^a{0}b", "^a{0,100}bcd",
        "^a[b]{9}", "^a[b]{10}", "^a[b]{20}", "^ab[cd]{2}ef", "^ab[cd]{20}",
        "^a[[bc]", "^[[ab]c", "^ab[[cd]", "^a[[]", "^a[[", "^abc[[", "^ab[[c]",
        "^[é]", "^[é]a*", "^a[é]*", "^[é]*", "^ab[é]c", "^[é]+", "^a[é]b{2}",
    ];

    [Fact]
    public async Task Scan_ComposedPatterns_ReportsExactlyThoseTheEngineCannotSeek()
    {
        var patterns = ComposedPatterns();
        var reported = new HashSet<(string Pattern, string Column)>();
        var queries = string.Join(
            "\nGO\n",
            patterns.SelectMany((pattern, index) => CodeColumns.Select(column =>
                $"CREATE PROCEDURE dbo.P_{column}_{index} AS SELECT {column} FROM dbo.Codes WHERE REGEXP_LIKE({column}, '{pattern}');")));
        var script = Ddl + "\n" + queries;
        var parseResult = SqlScriptParser.ParseText("codes.sql", script);
        var lineage = new LineageCatalog(new Dictionary<string, ResolvedRelation>(), new HashSet<string>(StringComparer.OrdinalIgnoreCase), new SkipLedger());
        foreach (var finding in NonSargablePredicateScanner.Scan(parseResult, CatalogBuilder.Build([parseResult]), lineage)
            .Where(finding => finding.Kind == SargabilityFindingKind.RegexpPatternNoLiteralPrefix))
        {
            reported.Add((finding.PredicateFragmentText!.Split('\'')[1], finding.ColumnName));
        }

        await using var connection = new SqlConnection(Options.BuildConnectionString(_databaseName));
        await connection.OpenAsync();
        var falseReports = new List<string>();
        var unexplainedMisses = new List<string>();
        var collationDependentMisses = new HashSet<(string Pattern, string Column)>();
        foreach (var pattern in patterns)
        {
            foreach (var column in CodeColumns)
            {
                var seekable = await CanSeekAsync(connection, column, pattern);
                var isReported = reported.Contains((pattern, column));
                if (seekable && isReported)
                {
                    falseReports.Add($"{column} {pattern}");
                }
                else if (!seekable && !isReported)
                {
                    if (pattern.Contains("[-]", StringComparison.Ordinal) || pattern.Contains("[é]", StringComparison.Ordinal))
                    {
                        collationDependentMisses.Add((pattern, column));
                    }
                    else
                    {
                        unexplainedMisses.Add($"{column} {pattern}");
                    }
                }
            }
        }

        Assert.True(falseReports.Count == 0, $"{falseReports.Count} reported patterns the engine seeks:\n{string.Join('\n', falseReports)}");
        Assert.True(unexplainedMisses.Count == 0, $"{unexplainedMisses.Count} unreported patterns the engine cannot seek:\n{string.Join('\n', unexplainedMisses)}");
        Assert.NotEmpty(reported);
        Assert.True(reported.Count < patterns.Count * CodeColumns.Length);
        Assert.Contains(("^[-]", "WindowsCode"), collationDependentMisses);
        Assert.DoesNotContain(("^[-]", "SqlCode"), collationDependentMisses);
        Assert.True(await CanSeekAsync(connection, "SqlCode", "^[-]"));
    }

    private static async Task<bool> CanSeekAsync(SqlConnection connection, string column, string pattern)
    {
        await using var command = connection.CreateCommand();
#pragma warning disable CA2100
        command.CommandText = $"SELECT {column} FROM dbo.Codes WITH (FORCESEEK) WHERE REGEXP_LIKE({column}, '{pattern}');";
#pragma warning restore CA2100
        try
        {
            await command.ExecuteNonQueryAsync();
            return true;
        }
        catch (SqlException exception) when (exception.Number == NoPlanUnderTheHintsError)
        {
            return false;
        }
    }

    public async Task InitializeAsync()
    {
        await new DatabaseProvisioner(Options).CreateFreshAsync(_databaseName);
        await new ScriptDeployer(Options).DeployAsync(Ddl, _databaseName);

        var parseResult = SqlScriptParser.ParseText("ddl.sql", Ddl);
        _catalog = CatalogBuilder.Build([parseResult]);
    }

    public async Task DisposeAsync() => await new DatabaseProvisioner(Options).DropIfExistsAsync(_databaseName);

    private static SargabilityFinding Finding(SargabilityFindingKind kind, string predicateFragmentText) =>
        new(kind, "DisplayName", Detail: null, "file.sql", 1, 1, TableQualifiedName: "dbo.Users", Indexed: true, PredicateFragmentText: predicateFragmentText);

    [Fact]
    public async Task VerifyAsync_LiteralPatternWithoutAnchoredPrefix_ConfirmsNoIndexSeek()
    {
        var finding = Finding(SargabilityFindingKind.RegexpPatternNoLiteralPrefix, "REGEXP_LIKE(DisplayName, '[Jj]ohn')");

        var result = await _verifier.VerifyAsync(_databaseName, finding, _catalog);

        Assert.Equal(Tier1Outcome.Confirmed, result.Outcome);
    }

    [Fact]
    public async Task VerifyAsync_AnchoredPureLiteralPattern_IsNotConfirmed()
    {
        var finding = Finding(SargabilityFindingKind.RegexpPatternNoLiteralPrefix, "REGEXP_LIKE(DisplayName, '^John')");

        var result = await _verifier.VerifyAsync(_databaseName, finding, _catalog);

        Assert.Equal(Tier1Outcome.NotConfirmed, result.Outcome);
    }

    [Fact]
    public async Task VerifyAsync_LiteralPatternWithAnchorButTrailingMetacharacter_ConfirmsNoIndexSeek()
    {
        var finding = Finding(SargabilityFindingKind.RegexpPatternNoLiteralPrefix, "REGEXP_LIKE(DisplayName, '^John$')");

        var result = await _verifier.VerifyAsync(_databaseName, finding, _catalog);

        Assert.Equal(Tier1Outcome.Confirmed, result.Outcome);
    }

    [Theory]
    [InlineData("^[a-c]")]
    [InlineData("^ab?")]
    [InlineData("^ab*")]
    [InlineData("^ab+")]
    [InlineData("^a{2,3}")]
    [InlineData("^a[bc]d")]
    [InlineData(@"^abc\.")]
    [InlineData(@"^[\d]")]
    [InlineData("^abc[^x]")]
    [InlineData("^ab[^x]c")]
    [InlineData("^a[^x]")]
    [InlineData("^abc[[]")]
    [InlineData(@"^\e12")]
    [InlineData(@"^\g12")]
    [InlineData(@"^\y12")]
    [InlineData("^[[]bc")]
    public async Task VerifyAsync_AnchoredClassOrQuantifiedLiteral_IsNotConfirmed(string pattern)
    {
        var finding = Finding(SargabilityFindingKind.RegexpPatternNoLiteralPrefix, $"REGEXP_LIKE(DisplayName, '{pattern}')");

        var result = await _verifier.VerifyAsync(_databaseName, finding, _catalog);

        Assert.Equal(Tier1Outcome.NotConfirmed, result.Outcome);
    }

    [Theory]
    [InlineData("^abc.*")]
    [InlineData("^a.c")]
    [InlineData("^(abc)")]
    [InlineData("^a|^b")]
    [InlineData(@"^\d")]
    [InlineData("^a?b")]
    [InlineData("^a*")]
    [InlineData("^[^a]")]
    [InlineData("^[^x]bc")]
    [InlineData("^ab[[:alpha:]]")]
    [InlineData(@"^\t12")]
    [InlineData(@"^\w12")]
    [InlineData(@"^\Qab\E")]
    [InlineData("^[[:alpha:]]")]
    public async Task VerifyAsync_PatternWithoutASeekableLeadingRun_ConfirmsNoIndexSeek(string pattern)
    {
        var finding = Finding(SargabilityFindingKind.RegexpPatternNoLiteralPrefix, $"REGEXP_LIKE(DisplayName, '{pattern}')");

        var result = await _verifier.VerifyAsync(_databaseName, finding, _catalog);

        Assert.Equal(Tier1Outcome.Confirmed, result.Outcome);
    }
}
