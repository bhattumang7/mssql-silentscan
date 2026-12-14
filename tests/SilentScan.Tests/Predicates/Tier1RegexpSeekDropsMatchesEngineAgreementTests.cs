using System.Diagnostics;
using System.Globalization;
using System.Text;
using Microsoft.Data.SqlClient;
using SilentScan.Core.Predicates;
using SilentScan.Live;
using SilentScan.Tests.Support;
using SilentScan.Verify;
using SilentScan.Verify.Deployment;
using Xunit.Abstractions;

namespace SilentScan.Tests.Predicates;

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.Tier1RegexpSeekDropsMatchesRuleId)]
public sealed class Tier1RegexpSeekDropsMatchesEngineAgreementTests(ITestOutputHelper output)
{
    private const string ExtraRows = "INSERT INTO dbo.T (Name) VALUES (CONCAT('x', CHAR(10), 'ab'));\nGO\n";

    internal sealed record Configuration(string Collation, string Type, int Length, bool Full)
    {
        public string Label => $"{Type}({Length}) {Collation}";

        public bool Unicode => Type.StartsWith('N');

        public string Literal(string pattern) => Unicode ? $"N'{pattern}'" : $"'{pattern}'";
    }

    private sealed record Outcome(string Statement, bool Reported, bool Seeks, int DefaultRows, int ScanRows)
    {
        public bool Loses => Seeks && DefaultRows < ScanRows;
    }

    private sealed record Shape(string Name, string Hint, string Where, bool ExpectReported, bool ExpectLoses);

    private static readonly Configuration[] GeneratedConfigurations =
    [
        new("Latin1_General_100_CI_AS", "VARCHAR", 40, true),
        new("Latin1_General_100_CS_AS", "NVARCHAR", 40, true),
        new("Latin1_General_100_BIN2", "VARCHAR", 40, true),
        new("Latin1_General_100_CI_AS", "CHAR", 10, true),
        new("Latin1_General_100_BIN2", "NCHAR", 10, true),
        new("Latin1_General_100_CI_AS", "VARCHAR", 3, true),
        new("Latin1_General_100_CS_AS", "NVARCHAR", 4, true),
        new("Latin1_General_100_BIN2", "CHAR", 4, true),
        new("Latin1_General_CI_AS", "VARCHAR", 40, false),
        new("Latin1_General_CS_AS", "VARCHAR", 40, false),
        new("Latin1_General_100_CI_AI", "VARCHAR", 40, false),
        new("Latin1_General_BIN", "VARCHAR", 40, false),
        new("Latin1_General_BIN2", "NVARCHAR", 40, false),
        new("SQL_Latin1_General_CP1_CI_AS", "VARCHAR", 40, false),
        new("SQL_Latin1_General_CP1_CS_AS", "NVARCHAR", 40, false),
        new("Latin1_General_100_CI_AS_SC_UTF8", "VARCHAR", 40, false),
        new("Latin1_General_100_CS_AS_SC_UTF8", "VARCHAR", 40, false),
    ];

    private static readonly string[] CountedClassWithATailBeyondFourCharacters =
    [
        "^a[b]{2,}c", "^a[b]{2}c", "^a[b]{2,}c|^abc", "^a[b]{2}c|^abc",
    ];

    private static readonly Dictionary<string, HashSet<string>> ConfigurationMisses = new(StringComparer.Ordinal)
    {
        ["CHAR(4) Latin1_General_100_BIN2"] = [.. CountedClassWithATailBeyondFourCharacters, "^a[b]{2,}c|^c$", "^a[b]{2}c|^c$"],
        ["VARCHAR(3) Latin1_General_100_CI_AS"] =
        [
            "^a[b]{2,}", "^a[b]{2}", "^a[b]{2,}|^abc", "^a[b]{2}|^abc", "^[b]{2,}c", "^[b]{2}c", "^a[b]{2,}c|^abc", "^a[b]{2}c|^abc",
        ],
        ["NVARCHAR(4) Latin1_General_100_CS_AS"] = [.. CountedClassWithATailBeyondFourCharacters],
    };

    private static readonly HashSet<string> KnownMisses = new(StringComparer.Ordinal);

    internal static readonly string[] NextValuePatterns =
    [
        "^[ab]?c$", "^[AB]?C$", "^[ab]?C$", "^[AB]?c$", "^[12]?3$", "^[89]?a$", "^[89]?A$", "^ab+|^ac$",
        "^AB+|^AC$", "^ab+|^AC$", "^AB+|^ac$", "^a1+|^a2$", "^a9+|^aa$", "^a9+|^aA$", "^[ab]?d$",
    ];

    private static readonly int[] NextValueMixedKindClasses = [2, 3, 5, 6];

    internal static readonly (string Collation, string Type, string Losses)[] NextValueGroups =
    [
        ("Latin1_General_100_CI_AS", "VARCHAR", "111111111111111"),
        ("Latin1_General_100_CI_AS", "NVARCHAR", "111111111111111"),
        ("Latin1_General_CI_AS", "VARCHAR", "111111111111111"),
        ("SQL_Latin1_General_CP1_CI_AS", "VARCHAR", "111111111111111"),
        ("Latin1_General_100_CI_AI", "VARCHAR", "111111111111111"),
        ("Latin1_General_BIN", "VARCHAR", "111111111111111"),
        ("Latin1_General_100_BIN2", "NVARCHAR", "111111111111111"),
        ("Latin1_General_100_CI_AS_SC_UTF8", "VARCHAR", "111111111111111"),
        ("Latin1_General_CS_AS", "VARCHAR", "011010101101011"),
        ("Latin1_General_100_CS_AS", "VARCHAR", "011010101101011"),
        ("Latin1_General_100_CS_AS_SC", "VARCHAR", "011010101101011"),
        ("Latin1_General_CS_AS", "NVARCHAR", "011011101101111"),
        ("Latin1_General_100_CS_AS", "NVARCHAR", "011011101101111"),
        ("Latin1_General_100_CS_AS_SC_UTF8", "VARCHAR", "011011101101111"),
        ("SQL_Latin1_General_CP1_CS_AS", "NVARCHAR", "011011101101111"),
        ("SQL_Latin1_General_CP1_CS_AS", "VARCHAR", "111111111011111"),
    ];

    public static TheoryData<string, string, string, bool> NextValueCases()
    {
        var cases = new TheoryData<string, string, string, bool>();
        foreach (var (collation, type, losses) in NextValueGroups)
        {
            for (var index = 0; index < NextValuePatterns.Length; index++)
            {
                cases.Add(collation, type, NextValuePatterns[index], losses[index] == '1' && !NextValueMixedKindClasses.Contains(index));
            }
        }

        return cases;
    }

    internal static string CoveringSetup(string collation, string type, int length, int filler)
    {
        var values = new List<string> { string.Empty };
        AddStrings(values, "abcdABCD", 3);
        AddStrings(values, "abc", 5);

        var builder = new StringBuilder();
        builder.Append(CultureInfo.InvariantCulture, $"CREATE TABLE dbo.T (Name {type}({length}) COLLATE {collation} NOT NULL);\nGO\nCREATE INDEX IX_T_Name ON dbo.T (Name);\nGO\n");
        foreach (var chunk in values.Where(v => v.Length <= length).Chunk(500))
        {
            builder.Append("INSERT INTO dbo.T (Name) VALUES ").AppendJoin(", ", chunk.Select(v => $"('{v}')")).Append(";\nGO\n");
        }

        if (length >= 4)
        {
            builder.Append(ExtraRows);
        }

        builder.Append(CultureInfo.InvariantCulture, $"INSERT INTO dbo.T (Name) SELECT TOP ({filler}) LEFT(CONCAT('k', ROW_NUMBER() OVER (ORDER BY (SELECT NULL))), {length}) FROM sys.all_columns AS a CROSS JOIN sys.all_columns AS b;\nGO\n");
        return builder.ToString();
    }

    private static void AddStrings(List<string> values, string alphabet, int maxLength)
    {
        var level = new List<string> { string.Empty };
        for (var length = 1; length <= maxLength; length++)
        {
            level = [.. level.SelectMany(prefix => alphabet.Select(letter => prefix + letter))];
            values.AddRange(level);
        }
    }

    internal static IEnumerable<string> GeneratedPatterns()
    {
        List<string> bases = [];
        foreach (var run in new[] { "a", "ab" })
        {
            foreach (var quantifier in new[] { "+", "*", "?", "{2}", "{2,}" })
            {
                bases.Add($"^{run}{quantifier}");
                bases.Add($"^{run}{quantifier}c");
            }
        }

        foreach (var prefix in new[] { string.Empty, "a" })
        {
            foreach (var quantifier in new[] { string.Empty, "+", "?", "{2}", "{0,2}", "{2,}" })
            {
                bases.AddRange(new[] { string.Empty, "c", "d" }.Select(tail => $"^{prefix}[ab]{quantifier}{tail}"));
                bases.AddRange(new[] { string.Empty, "c" }.Select(tail => $"^{prefix}[b]{quantifier}{tail}"));
            }
        }

        return bases
            .SelectMany(pattern => new[] { string.Empty, "|cd", "|^abc", "|^c$", "|ab" }.Select(alternative => pattern + alternative))
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal);
    }

    [Fact]
    public async Task GeneratedPatterns_InEveryConfiguration_EveryReportedPatternLosesRowsThere_AndEveryOtherLossIsAKnownMiss()
    {
        var clock = Stopwatch.StartNew();
        var all = GeneratedPatterns().ToList();
        var failures = new List<string>();
        var losingAnywhere = new HashSet<string>(StringComparer.Ordinal);
        var reportedAnywhere = 0;

        foreach (var configuration in GeneratedConfigurations)
        {
            var patterns = configuration.Full ? all : all.Where((_, index) => index % 3 == 0).ToList();
            var specific = ConfigurationMisses.TryGetValue(configuration.Label, out var listed) ? listed : [];
            var unreportedLosses = new HashSet<string>(StringComparer.Ordinal);
            var statements = patterns.Select(p => $"SELECT COUNT(*) FROM dbo.T WHERE REGEXP_LIKE(Name, {configuration.Literal(p)})").ToList();
            var outcomes = await JudgeAsync(CoveringSetup(configuration.Collation, configuration.Type, configuration.Length, 20000), statements, scanWhere: i => $"REGEXP_LIKE(Name, {configuration.Literal(patterns[i])})");

            for (var i = 0; i < patterns.Count; i++)
            {
                var outcome = outcomes[i];
                if (outcome.Reported)
                {
                    reportedAnywhere++;
                    if (!outcome.Loses)
                    {
                        failures.Add($"{configuration.Label}: reported {patterns[i]} but seek={outcome.Seeks} default={outcome.DefaultRows} scan={outcome.ScanRows}");
                    }

                    if (KnownMisses.Contains(patterns[i]))
                    {
                        failures.Add($"{configuration.Label}: listed as a known miss of every configuration but reported here: {patterns[i]}");
                    }
                }

                if (outcome.Loses)
                {
                    losingAnywhere.Add(patterns[i]);
                    if (!outcome.Reported)
                    {
                        unreportedLosses.Add(patterns[i]);
                        if (!KnownMisses.Contains(patterns[i]) && !specific.Contains(patterns[i]))
                        {
                            failures.Add($"{configuration.Label}: loses rows, is not reported and is not a known miss: {patterns[i]}");
                        }
                    }
                }
            }

            failures.AddRange(specific.Where(p => !unreportedLosses.Contains(p)).Order(StringComparer.Ordinal).Select(p => $"{configuration.Label}: listed as a known miss of this configuration but it is reported or loses nothing here: {p}"));
        }

        failures.AddRange(KnownMisses.Where(p => !losingAnywhere.Contains(p)).Order(StringComparer.Ordinal).Select(p => $"listed as a known miss but loses nothing in any configuration: {p}"));
        output.WriteLine($"generated patterns: {all.Count}, configurations: {GeneratedConfigurations.Length}, reported: {reportedAnywhere}, elapsed: {clock.Elapsed}");
        Assert.True(reportedAnywhere > 0, "The generated set reported nothing.");
        Assert.True(failures.Count == 0, $"{failures.Count} generated-pattern check(s) failed:\n{string.Join('\n', failures.Take(80))}");
    }

    [Fact]
    public async Task TheValueAfterTheRange_IsReportedExactlyWhereTheServerLosesIt()
    {
        const string extraRows = "INSERT INTO dbo.T (Name) VALUES ('3'), ('a2'), ('aa'), ('aA'), ('a'), ('A'), ('2'), ('1'), ('9'), ('a9'), ('a1');\nGO\n";
        var failures = new List<string>();
        foreach (var (collation, type, losses) in NextValueGroups)
        {
            var shapes = NextValuePatterns
                .Select((pattern, index) => new Shape(pattern, string.Empty, $"REGEXP_LIKE(Name, '{pattern}')", losses[index] == '1' && !NextValueMixedKindClasses.Contains(index), losses[index] == '1'))
                .ToList();
            var statements = shapes.Select(s => $"SELECT COUNT(*) FROM dbo.T WHERE {s.Where}").ToList();
            var outcomes = await JudgeAsync(CoveringSetup(collation, type, 10, 2000) + extraRows, statements, scanWhere: i => shapes[i].Where);
            for (var i = 0; i < shapes.Count; i++)
            {
                var outcome = outcomes[i];
                if (!outcome.Seeks || outcome.Reported != shapes[i].ExpectReported || outcome.Loses != shapes[i].ExpectLoses)
                {
                    failures.Add($"{type}(10) {collation} {shapes[i].Name}: seeks={outcome.Seeks} reported={outcome.Reported} (expected {shapes[i].ExpectReported}) loses={outcome.Loses} (expected {shapes[i].ExpectLoses}; default={outcome.DefaultRows} scan={outcome.ScanRows})");
                }
            }
        }

        Assert.True(failures.Count == 0, $"{failures.Count} next-value check(s) failed:\n{string.Join('\n', failures.Take(120))}");
    }

    [Fact]
    public async Task FixedLengthColumns_ReportOnlyWitnessesThePaddedValueCanHold()
    {
        (string Name, string Where, bool PaddedReported, bool PaddedLoses, bool VariableReported, bool VariableLoses)[] shapes =
        [
            ("end-anchored alternative", "REGEXP_LIKE(Name, '^ab+|^cd$')", false, false, true, true),
            ("end-anchored optional class whose tail is the next value","REGEXP_LIKE(Name, '^[ab]?c$')", false, false, true, true),
            ("end-anchored optional class", "REGEXP_LIKE(Name, '^[ab]?d$')", false, false, true, true),
            ("end-anchored unanchored alternative", "REGEXP_LIKE(Name, '^ab+|cd$')", false, true, true, true),
            ("alternative without an end anchor", "REGEXP_LIKE(Name, '^ab+|cd')", true, true, true, true),
            ("optional class with a tail", "REGEXP_LIKE(Name, '^[ab]?c')", true, true, true, true),
            ("optional class with an empty tail", "REGEXP_LIKE(Name, '^[ab]?')", true, true, true, true),
            ("alternative that fits the column with its extension", "REGEXP_LIKE(Name, '^ab+|cdefghijk')", true, true, true, true),
            ("alternative that fills the column without room for its extension", "REGEXP_LIKE(Name, '^ab+|cdefghijkl')", true, true, true, true),
        ];

        foreach (var (collation, type) in new[] { ("Latin1_General_100_CI_AS", "CHAR"), ("Latin1_General_100_BIN2", "NCHAR"), ("Latin1_General_100_CI_AS", "VARCHAR"), ("Latin1_General_100_BIN2", "NVARCHAR") })
        {
            var padded = !type.Contains("VAR", StringComparison.Ordinal);
            var expected = shapes
                .Select(s => new Shape(s.Name, string.Empty, s.Where, padded ? s.PaddedReported : s.VariableReported, padded ? s.PaddedLoses : s.VariableLoses))
                .ToList();
            var setup = CoveringSetup(collation, type, 10, 20000) + "INSERT INTO dbo.T (Name) VALUES ('xxxxxxxxcd'), ('cdefghijk'), ('cdefghijkl');\nGO\n";
            await AssertShapesAsync($"{type}(10) {collation}", setup, expected);
        }
    }

    [Fact]
    public async Task AnAlternativeThatFillsAShortColumn_IsReportedWhereTheServerLosesIt()
    {
        List<Shape> shapes =
        [
            new("alternative that fills the column", string.Empty, "REGEXP_LIKE(Name, '^ab+|cd')", true, true),
            new("alternative longer than the column", string.Empty, "REGEXP_LIKE(Name, '^ab+|cde')", false, false),
        ];

        foreach (var (collation, type) in new[] { ("Latin1_General_100_CI_AS", "CHAR"), ("Latin1_General_100_BIN2", "NCHAR"), ("Latin1_General_100_CI_AS", "VARCHAR"), ("Latin1_General_100_BIN2", "NVARCHAR") })
        {
            await AssertShapesAsync($"{type}(2) {collation}", CoveringSetup(collation, type, 2, 20000), shapes);
        }
    }

    [Fact]
    public async Task TableHintsThatPreventTheSeek_LeaveNothingToReport()
    {
        const string alternation = "REGEXP_LIKE(Name, '^ab+|cd')";
        List<Shape> shapes =
        [
            new("no hint", string.Empty, alternation, true, true),
            new("FORCESEEK", "WITH (FORCESEEK)", alternation, true, true),
            new("NOLOCK", "WITH (NOLOCK)", alternation, true, true),
            new("FORCESCAN", "WITH (FORCESCAN)", alternation, false, false),
            new("INDEX(0)", "WITH (INDEX(0))", alternation, false, false),
            new("FORCESCAN with NOLOCK", "WITH (NOLOCK, FORCESCAN)", alternation, false, false),
            new("INDEX naming the index", "WITH (INDEX(IX_T_Name))", alternation, true, true),
            new("multiline flag, no hint", string.Empty, "REGEXP_LIKE(Name, '^ab', 'm')", true, true),
            new("multiline flag, FORCESCAN", "WITH (FORCESCAN)", "REGEXP_LIKE(Name, '^ab', 'm')", false, false),
            new("multiline flag, INDEX(0)", "WITH (INDEX(0))", "REGEXP_LIKE(Name, '^ab', 'm')", false, false),
        ];
        await AssertShapesAsync("VARCHAR(40) Latin1_General_100_CI_AS", CoveringSetup("Latin1_General_100_CI_AS", "VARCHAR", 40, 20000), shapes);

        List<Shape> binary =
        [
            new("ignore case flag, no hint", string.Empty, "REGEXP_LIKE(Name, '^ab', 'i')", true, true),
            new("ignore case flag, FORCESCAN", "WITH (FORCESCAN)", "REGEXP_LIKE(Name, '^ab', 'i')", false, false),
            new("ignore case flag, INDEX(0)", "WITH (INDEX(0))", "REGEXP_LIKE(Name, '^ab', 'i')", false, false),
        ];
        await AssertShapesAsync("VARCHAR(40) Latin1_General_100_BIN2", CoveringSetup("Latin1_General_100_BIN2", "VARCHAR", 40, 20000), binary);
    }

    [Fact]
    public async Task OtherFiltersOnTheSameColumn_ThatRuleOutTheLostRows_LeaveNothingToReport()
    {
        const string alternation = "REGEXP_LIKE(Name, '^ab+|cd')";
        List<Shape> shapes =
        [
            new("alone", string.Empty, alternation, true, true),
            new("function of the same column", string.Empty, "REGEXP_LIKE(Name, '^ab+|cd') AND LEN(Name) > 0", false, true),
            new("LIKE prefix that keeps the range", string.Empty, "REGEXP_LIKE(Name, '^ab+|cd') AND Name LIKE 'ab%'", false, false),
            new("equality", string.Empty, "REGEXP_LIKE(Name, '^ab+|cd') AND Name = 'cd'", false, false),
            new("IN list", string.Empty, "REGEXP_LIKE(Name, '^ab+|cd') AND Name IN ('cd', 'ab')", false, false),
            new("inequality", string.Empty, "REGEXP_LIKE(Name, '^ab+|cd') AND Name <> 'zz'", false, true),
            new("multiline, LIKE prefix", string.Empty, "REGEXP_LIKE(Name, '^ab', 'm') AND Name LIKE 'ab%'", false, false),
        ];
        await AssertShapesAsync("VARCHAR(40) Latin1_General_100_CI_AS", CoveringSetup("Latin1_General_100_CI_AS", "VARCHAR", 40, 20000), shapes);

        List<Shape> binary =
        [
            new("ignore case, LIKE prefix", string.Empty, "REGEXP_LIKE(Name, '^ab', 'i') AND Name LIKE 'ab%'", false, false),
            new("ignore case, alone", string.Empty, "REGEXP_LIKE(Name, '^ab', 'i')", true, true),
        ];
        await AssertShapesAsync("VARCHAR(40) Latin1_General_100_BIN2", CoveringSetup("Latin1_General_100_BIN2", "VARCHAR", 40, 20000), binary);
    }

    [Fact]
    public async Task CheckConstraintsOnTheColumn_ThatCanRuleOutTheLostRows_LeaveNothingToReport()
    {
        const string setup = """
            CREATE TABLE dbo.T (Name VARCHAR(40) COLLATE Latin1_General_100_CI_AS NOT NULL CONSTRAINT CK_T_Name CHECK (Name LIKE 'ab%'), Other INT NOT NULL CONSTRAINT CK_T_Other CHECK (Other > 0));
            GO
            CREATE INDEX IX_T_Name ON dbo.T (Name);
            GO
            INSERT INTO dbo.T (Name, Other) VALUES ('ab', 1), ('abb', 1), ('abc', 1), ('abbb', 1), ('abd', 1);
            GO
            INSERT INTO dbo.T (Name, Other) SELECT TOP (20000) CONCAT('abk', ROW_NUMBER() OVER (ORDER BY (SELECT NULL))), 1 FROM sys.all_columns AS a CROSS JOIN sys.all_columns AS b;
            GO
            """;
        List<Shape> shapes = [new("check on the column", string.Empty, "REGEXP_LIKE(Name, '^ab+|cd')", false, false)];
        await AssertShapesAsync("check constraint on the column", setup, shapes);

        const string unrelated = """
            CREATE TABLE dbo.T (Name VARCHAR(40) COLLATE Latin1_General_100_CI_AS NOT NULL, Other INT NOT NULL CONSTRAINT CK_T_Other CHECK (Other > 0));
            GO
            CREATE INDEX IX_T_Name ON dbo.T (Name);
            GO
            INSERT INTO dbo.T (Name, Other) VALUES ('ab', 1), ('abb', 1), ('cd', 1), ('cda', 1), ('abd', 1);
            GO
            INSERT INTO dbo.T (Name, Other) SELECT TOP (20000) CONCAT('k', ROW_NUMBER() OVER (ORDER BY (SELECT NULL))), 1 FROM sys.all_columns AS a CROSS JOIN sys.all_columns AS b;
            GO
            """;
        List<Shape> others = [new("check on another column", string.Empty, "REGEXP_LIKE(Name, '^ab+|cd')", true, true)];
        await AssertShapesAsync("check constraint on another column", unrelated, others);
    }

    [Fact]
    public async Task Disjunctions_ReportNothingAndTheMissedLossesAreKnown()
    {
        List<Shape> shapes =
        [
            new("alternative or an unseekable filter", string.Empty, "REGEXP_LIKE(Name, '^ab+|cd') OR Name LIKE '%b'", false, false),
            new("alternative or a seekable filter", string.Empty, "REGEXP_LIKE(Name, '^ab+|cd') OR Name = 'zz'", false, true),
            new("multiline or an unseekable filter", string.Empty, "REGEXP_LIKE(Name, '^ab', 'm') OR Name LIKE '%b'", false, false),
            new("multiline or a seekable filter", string.Empty, "REGEXP_LIKE(Name, '^ab', 'm') OR Name = 'zz'", false, true),
            new("negated", string.Empty, "NOT REGEXP_LIKE(Name, '^ab+|cd')", false, false),
        ];
        await AssertShapesAsync("VARCHAR(40) Latin1_General_100_CI_AS", CoveringSetup("Latin1_General_100_CI_AS", "VARCHAR", 40, 20000), shapes);

        List<Shape> binary =
        [
            new("ignore case or an unseekable filter", string.Empty, "REGEXP_LIKE(Name, '^ab', 'i') OR Name LIKE '%b'", false, false),
            new("ignore case or a seekable filter", string.Empty, "REGEXP_LIKE(Name, '^ab', 'i') OR Name = 'zz'", false, true),
        ];
        await AssertShapesAsync("VARCHAR(40) Latin1_General_100_BIN2", CoveringSetup("Latin1_General_100_BIN2", "VARCHAR", 40, 20000), binary);
    }

    [Fact]
    public async Task AlternativesThatMayMatchAnywhere_AreReportedBesideAnyRunOrClass()
    {
        List<Shape> shapes =
        [
            new("run then repeat", string.Empty, "REGEXP_LIKE(Name, '^a+|ab')", true, true),
            new("class then repeat", string.Empty, "REGEXP_LIKE(Name, '^[ab]+c|ab')", true, true),
            new("single character class", string.Empty, "REGEXP_LIKE(Name, '^[b]+c|cd')", true, true),
            new("run then single character class", string.Empty, "REGEXP_LIKE(Name, '^a[b]+c|cd')", true, true),
            new("anchored value outside a single character class run", string.Empty, "REGEXP_LIKE(Name, '^a[b]+|^c$')", true, true),
            new("anchored value below a single character class", string.Empty, "REGEXP_LIKE(Name, '^[b]+c|^abc')", true, true),
            new("counted single character class with no run", string.Empty, "REGEXP_LIKE(Name, '^[b]{2}')", true, true),
            new("counted single character class with a tail and no run", string.Empty, "REGEXP_LIKE(Name, '^[b]{2,}c')", true, true),
            new("single character class alone", string.Empty, "REGEXP_LIKE(Name, '^[b]+c')", false, false),
            new("anchored alternative inside the run", string.Empty, "REGEXP_LIKE(Name, '^a+|^ab')", false, false),
            new("anchored alternative inside the class", string.Empty, "REGEXP_LIKE(Name, '^[ab]+|^ab')", false, false),
        ];

        foreach (var (collation, type) in new[] { ("Latin1_General_100_CI_AS", "VARCHAR"), ("Latin1_General_100_BIN2", "NVARCHAR"), ("Latin1_General_100_CS_AS", "NVARCHAR"), ("SQL_Latin1_General_CP1_CI_AS", "VARCHAR") })
        {
            await AssertShapesAsync($"{type}(40) {collation}", CoveringSetup(collation, type, 40, 20000), shapes);
        }
    }

    [Fact]
    public async Task AlternativesAfterEveryPrefixStop_AreReportedWhereTheServerLosesRows()
    {
        List<Shape> shapes =
        [
            new("star after a run", string.Empty, "REGEXP_LIKE(Name, '^abc*|d')", true, true),
            new("class after a run", string.Empty, "REGEXP_LIKE(Name, '^a[bc]|d')", true, true),
            new("counted once", string.Empty, "REGEXP_LIKE(Name, '^ab{1}|cd')", true, true),
            new("negated class after a run", string.Empty, "REGEXP_LIKE(Name, '^ab[^c]|d')", true, true),
            new("leading class", string.Empty, "REGEXP_LIKE(Name, '^[ab]|cd')", true, true),
            new("leading star class", string.Empty, "REGEXP_LIKE(Name, '^[ab]*c')", true, true),
            new("leading optional class", string.Empty, "REGEXP_LIKE(Name, '^[ab]?c')", true, true),
            new("plus after a run", string.Empty, "REGEXP_LIKE(Name, '^ab+|cd')", true, true),
            new("class range after a run", string.Empty, "REGEXP_LIKE(Name, '^a[b-c]|d')", true, true),
            new("leading class range", string.Empty, "REGEXP_LIKE(Name, '^[a-b]|cd')", true, true),
            new("leading optional class range", string.Empty, "REGEXP_LIKE(Name, '^[a-b]?c')", true, true),
            new("optional class range with a tail after the range", string.Empty, "REGEXP_LIKE(Name, '^[a-c]?d')", true, true),
            new("negated class with an alternative inside the run", string.Empty, "REGEXP_LIKE(Name, '^ab[^c]|^abd')", false, false),
            new("negated class alone", string.Empty, "REGEXP_LIKE(Name, '^ab[^c]')", false, false),
            new("class range with an alternative inside the class", string.Empty, "REGEXP_LIKE(Name, '^[a-c]+|^ab')", false, false),
        ];

        foreach (var (collation, type) in new[] { ("Latin1_General_100_BIN2", "VARCHAR"), ("Latin1_General_100_CI_AS", "VARCHAR"), ("SQL_Latin1_General_CP1_CI_AS", "NVARCHAR") })
        {
            await AssertShapesAsync($"{type}(40) {collation}", CoveringSetup(collation, type, 40, 20000), shapes);
        }
    }

    [Fact]
    public async Task UnusualPatterns_ScanFinishesAndReportsNothing()
    {
        List<string> patterns =
        [
            "^ab{99999999999}", "^ab{99999999999}|cd", "^a[b]{99999999999}", "^ab+(?i)|cd", "^ab+\\Q|\\Ecd", "^ab+|",
        ];
        var statements = patterns.Select(p => $"SELECT COUNT(*) FROM dbo.T WHERE REGEXP_LIKE(Name, '{p}')").ToList();
        var outcomes = await JudgeAsync(CoveringSetup("Latin1_General_100_CI_AS", "VARCHAR", 40, 20000), statements, scanWhere: i => $"REGEXP_LIKE(Name, '{patterns[i]}')");
        var reported = patterns.Where((_, i) => outcomes[i].Reported).ToList();
        Assert.True(reported.Count == 0, $"Reported: {string.Join(", ", reported)}");
    }

    private static async Task AssertShapesAsync(string label, string setup, IReadOnlyList<Shape> shapes)
    {
        var statements = shapes.Select(s => $"SELECT COUNT(*) FROM dbo.T {s.Hint} WHERE {s.Where}").ToList();
        var outcomes = await JudgeAsync(setup, statements, scanWhere: i => shapes[i].Where);
        var failures = new List<string>();
        for (var i = 0; i < shapes.Count; i++)
        {
            var shape = shapes[i];
            var outcome = outcomes[i];
            if (outcome.Reported != shape.ExpectReported || outcome.Loses != shape.ExpectLoses)
            {
                failures.Add($"{label} / {shape.Name}: reported={outcome.Reported} (expected {shape.ExpectReported}), loses={outcome.Loses} (expected {shape.ExpectLoses}; seek={outcome.Seeks} default={outcome.DefaultRows} scan={outcome.ScanRows})");
            }

            if (outcome.Reported && !outcome.Loses)
            {
                failures.Add($"{label} / {shape.Name}: reported but the engine loses nothing");
            }
        }

        Assert.True(failures.Count == 0, $"{failures.Count} shape check(s) failed:\n{string.Join('\n', failures)}");
    }

    private static async Task<List<Outcome>> JudgeAsync(string setup, List<string> statements, Func<int, string> scanWhere)
    {
        var script = new StringBuilder(setup).Append('\n');
        for (var i = 0; i < statements.Count; i++)
        {
            script.Append(CultureInfo.InvariantCulture, $"CREATE PROCEDURE dbo.J{i} AS {statements[i]};\nGO\n");
        }

        var options = SqlServerOptions.LocalDockerLatest;
        var database = await BlankDatabasePool.Shared.RentAsync(options, null, 170);
        try
        {
            await new ScriptDeployer(options).DeployAsync(script.ToString(), database);
            var report = (await LiveScanRunner.RunAsync(options.BuildConnectionString(database))).Report;
            var reported = report.FindingsByRuleId.Values
                .SelectMany(findings => findings)
                .OfType<SargabilityFinding>()
                .Where(finding => finding.Kind == SargabilityFindingKind.RegexpSeekDropsMatches)
                .Select(finding => finding.SourcePath)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            await using var connection = new SqlConnection(options.BuildConnectionString(database));
            await connection.OpenAsync();
            List<Outcome> outcomes = [];
            for (var i = 0; i < statements.Count; i++)
            {
                var seeks = await PlanSeeksAsync(connection, statements[i]);
                var defaultRows = await CountAsync(connection, statements[i]);
                var scanRows = await CountAsync(connection, $"SELECT COUNT(*) FROM dbo.T WITH (FORCESCAN) WHERE {scanWhere(i)}");
                outcomes.Add(new Outcome(statements[i], reported.Contains($"dbo.J{i}"), seeks, defaultRows, scanRows));
            }

            return outcomes;
        }
        finally
        {
            SqlConnection.ClearAllPools();
            await BlankDatabasePool.Shared.ReturnAsync(database);
        }
    }

    private static async Task<int> CountAsync(SqlConnection connection, string sql)
    {
        await using var command = new SqlCommand(sql, connection) { CommandTimeout = 120 };
        return (int)(await command.ExecuteScalarAsync())!;
    }

    private static async Task<bool> PlanSeeksAsync(SqlConnection connection, string sql)
    {
        await using (var on = new SqlCommand("SET SHOWPLAN_XML ON;", connection))
        {
            await on.ExecuteNonQueryAsync();
        }

        try
        {
            await using var command = new SqlCommand(sql, connection) { CommandTimeout = 120 };
            var plan = (string)(await command.ExecuteScalarAsync())!;
            return plan.Contains("PhysicalOp=\"Index Seek\"", StringComparison.Ordinal) && plan.Contains("<SeekPredicates>", StringComparison.Ordinal);
        }
        finally
        {
            await using var off = new SqlCommand("SET SHOWPLAN_XML OFF;", connection);
            await off.ExecuteNonQueryAsync();
        }
    }
}
