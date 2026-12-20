using SilentScan.Core.Predicates;
using SilentScan.Tests.Support;

namespace SilentScan.Tests.Predicates;

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.Tier1RegexpSeekDropsMatchesRuleId)]
public sealed class Tier1RegexpSeekDropsMatchesPairedOracleTests : RuleOracle
{
    private const string Multiline = "multiline-flag";

    private const string BinaryIgnoreCase = "ignore-case-flag-on-binary-collation";

    private const string AlternationAfterQuantifier = "alternation-after-quantifier";

    private const string AlternationAfterClass = "alternation-after-class";

    private const string OptionalClass = "optional-class";

    private const string CountedSingleClass = "counted-single-class";

    private const string Rows = """
        INSERT INTO dbo.T (Name) VALUES ('_abc1'), ('_ABC2'), ('john1'), ('JOHN2'), ('John3'), (CONCAT('x', CHAR(10), 'john4')), ('1201'), ('1202');
        GO
        INSERT INTO dbo.T (Name) SELECT TOP (2000) CONCAT('k', ROW_NUMBER() OVER (ORDER BY (SELECT NULL))) FROM sys.all_columns;
        GO
        """;

    private const string Binary = """
        CREATE TABLE dbo.T (Name VARCHAR(40) COLLATE Latin1_General_100_BIN2 NOT NULL);
        GO
        CREATE INDEX IX_T_Name ON dbo.T (Name);
        GO

        """ + Rows;

    private const string Insensitive = """
        CREATE TABLE dbo.T (Name VARCHAR(40) COLLATE Latin1_General_100_CI_AS NOT NULL);
        GO
        CREATE INDEX IX_T_Name ON dbo.T (Name);
        GO

        """ + Rows;

    private static readonly string CoveringBinary = Tier1RegexpSeekDropsMatchesEngineAgreementTests.CoveringSetup("Latin1_General_100_BIN2", "VARCHAR", 40, 2000);

    private static readonly string CoveringInsensitive = Tier1RegexpSeekDropsMatchesEngineAgreementTests.CoveringSetup("Latin1_General_100_CI_AS", "VARCHAR", 40, 2000);

    private static readonly string CoveringSensitive = Tier1RegexpSeekDropsMatchesEngineAgreementTests.CoveringSetup("Latin1_General_100_CS_AS", "VARCHAR", 40, 2000);

    private static string Counting(string pattern, string flags) =>
        $"SELECT COUNT(*) AS Matches FROM dbo.T WHERE REGEXP_LIKE(Name, '{pattern}', '{flags}');";

    private static string CountingWithoutFlags(string pattern) =>
        $"SELECT COUNT(*) AS Matches FROM dbo.T WHERE REGEXP_LIKE(Name, '{pattern}');";

    protected override IReadOnlyList<string> ScannerOnlyForms => [StatementForms.Procedure, StatementForms.View];

    protected override IReadOnlyList<Func<IFinding, IFinding>> ClaimMutations { get; } =
    [
        finding => ((SargabilityFinding)finding) with { TableQualifiedName = "dbo.Other" },
        finding => ((SargabilityFinding)finding) with { PredicateFragmentText = null },
    ];

    protected override IReadOnlyList<OracleCase> FiringCases { get; } =
    [
        new(Multiline, Insensitive, Counting("^john", "m")),
        new(BinaryIgnoreCase, Binary, Counting("^john", "i")),
        new("ignore-case-flag-behind-an-underscore", Binary, Counting("^_abc", "i"), BinaryIgnoreCase),
        new(AlternationAfterQuantifier, CoveringInsensitive, CountingWithoutFlags("^ab+|cd")),
        new("alternation-after-star-quantifier", CoveringInsensitive, CountingWithoutFlags("^ab*|cd"), AlternationAfterQuantifier),
        new("alternation-after-quantifier-with-case-flag", CoveringInsensitive, Counting("^ab+|cd", "c"), AlternationAfterQuantifier),
        new("alternation-after-quantifier-with-dot-all-flag", CoveringInsensitive, Counting("^ab+|cd", "s"), AlternationAfterQuantifier),
        new(AlternationAfterClass, CoveringInsensitive, CountingWithoutFlags("^[ab]+c|cd")),
        new(OptionalClass, CoveringInsensitive, CountingWithoutFlags("^[ab]?c")),
        new("optional-class-after-literal", CoveringInsensitive, CountingWithoutFlags("^a[ab]*"), OptionalClass),
        new(CountedSingleClass, CoveringInsensitive, CountingWithoutFlags("^a[b]{2}")),
        new("alternation-after-quantifier-on-binary-collation", CoveringBinary, CountingWithoutFlags("^ab+|cd"), AlternationAfterQuantifier),
        new("optional-class-on-binary-collation", CoveringBinary, CountingWithoutFlags("^[ab]?c"), OptionalClass),
        new("optional-mixed-digit-letter-class", CoveringSensitive, CountingWithoutFlags("^[a9]?c"), OptionalClass),
        new("counted-single-class-on-binary-collation", CoveringBinary, CountingWithoutFlags("^a[b]{2}"), CountedSingleClass),
        new("alternation-after-quantifier-on-sensitive-collation", CoveringSensitive, CountingWithoutFlags("^ab+|cd"), AlternationAfterQuantifier),
        new("optional-class-on-sensitive-collation", CoveringSensitive, CountingWithoutFlags("^[ab]?c"), OptionalClass),
        new("counted-single-class-on-sensitive-collation", CoveringSensitive, CountingWithoutFlags("^a[b]{2}"), CountedSingleClass),
        new("counted-single-class-anchored-on-insensitive-collation", CoveringInsensitive, CountingWithoutFlags("^a[b]{2}$"), CountedSingleClass),
        new("three-counted-characters-anchored-on-sensitive-collation", CoveringSensitive, CountingWithoutFlags("^a[b]{3}$"), CountedSingleClass),
    ];

    protected override IReadOnlyList<SilentCase> SilentCases { get; } =
    [
        new(new("ignore-case-flag-on-insensitive-collation", Insensitive, Counting("^john", "i")), Multiline),
        new(new("case-sensitive-flag-on-binary-collation", Binary, Counting("^john", "c")), BinaryIgnoreCase),
        new(new("pattern-without-letters", Binary, Counting("^120", "i")), BinaryIgnoreCase),
        new(new("flags-without-multiline", Insensitive, Counting("^john", "s")), Multiline),
        new(new("literal-prefix-only", CoveringInsensitive, CountingWithoutFlags("^ab"), "range-covers-every-match"), AlternationAfterQuantifier),
        new(new("alternative-inside-range", CoveringInsensitive, CountingWithoutFlags("^ab+|^abc")), AlternationAfterQuantifier),
        new(new("mandatory-class", CoveringInsensitive, CountingWithoutFlags("^[ab]+c"), "range-covers-every-match"), OptionalClass),
        new(new("optional-class-tail-inside-range", CoveringInsensitive, CountingWithoutFlags("^a[bc]?c")), OptionalClass),
        new(new("single-class-repeating-last-literal", CoveringInsensitive, CountingWithoutFlags("^ab[b]{2}")), CountedSingleClass),
        new(new("single-class-optional", CoveringInsensitive, CountingWithoutFlags("^a[b]?"), "range-covers-every-match"), CountedSingleClass),
        new(new("single-class-counted-once", CoveringInsensitive, CountingWithoutFlags("^ab[c]{1}"), "range-covers-every-match"), CountedSingleClass),
        new(new("counted-single-class-anchored-at-end", CoveringSensitive, CountingWithoutFlags("^a[b]{2}$")), "counted-single-class-on-sensitive-collation"),
    ];
}
