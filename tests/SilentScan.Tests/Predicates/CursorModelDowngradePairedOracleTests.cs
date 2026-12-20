using SilentScan.Core.Predicates;
using SilentScan.Tests.Support;

namespace SilentScan.Tests.Predicates;

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.QueryAntiPatternCursorModelDowngradedRuleId)]
public sealed class CursorModelDowngradePairedOracleTests : RuleOracle
{
    private const string Setup = """
        CREATE TABLE dbo.K (Id INT NOT NULL PRIMARY KEY);
        GO
        CREATE TABLE dbo.H (Id INT NOT NULL);
        GO
        CREATE TABLE dbo.V (Id INT NOT NULL PRIMARY KEY, Rank INT NOT NULL);
        GO
        INSERT INTO dbo.K VALUES (1), (2), (3);
        GO
        INSERT INTO dbo.H VALUES (1), (2), (3);
        GO
        """;

    private const string Distinct = "keyset-over-distinct";

    protected override int? MinimumCompatibilityLevel => 130;

    private static IFinding OnAnotherCursor(IFinding finding) =>
        ((QueryAntiPatternFinding)finding) with { CursorName = "other_cursor" };

    protected override IReadOnlyList<string> ScannerOnlyForms => [StatementForms.Procedure, StatementForms.DynamicSql];

    protected override IReadOnlyList<Func<IFinding, IFinding>> ClaimMutations { get; } = [OnAnotherCursor];

    protected override IReadOnlyList<OracleCase> FiringCases { get; } =
    [
        new(Distinct, Setup, "DECLARE c CURSOR LOCAL KEYSET FOR SELECT DISTINCT Id FROM dbo.K;"),
        new("dynamic-over-group-by", Setup, "DECLARE c CURSOR LOCAL DYNAMIC FOR SELECT Id, COUNT(*) AS C FROM dbo.K GROUP BY Id;"),
        new("keyset-over-join-with-a-heap", Setup, "DECLARE c CURSOR LOCAL KEYSET FOR SELECT k.Id FROM dbo.K AS k JOIN dbo.H AS h ON h.Id = k.Id;"),
        new("dynamic-ordered-without-an-index", Setup, "DECLARE c CURSOR LOCAL DYNAMIC FOR SELECT Id, Rank FROM dbo.V ORDER BY Rank;"),
        new("dynamic-ordered-with-where-without-an-index", Setup, "DECLARE c CURSOR LOCAL DYNAMIC FOR SELECT Id, Rank FROM dbo.V WHERE Id > 0 ORDER BY Rank;", "dynamic-ordered-without-an-index"),
        new("dynamic-over-top", Setup, "DECLARE c CURSOR LOCAL DYNAMIC FOR SELECT TOP (2) Id FROM dbo.K;"),
        new("dynamic-over-top-of-a-heap", Setup, "DECLARE c CURSOR LOCAL DYNAMIC FOR SELECT TOP (2) Id FROM dbo.H;"),
        new("dynamic-over-offset", Setup, "DECLARE c CURSOR LOCAL DYNAMIC FOR SELECT Id FROM dbo.K ORDER BY Id OFFSET 0 ROWS;"),
        new("dynamic-join-ordered-without-an-index", Setup, "DECLARE c CURSOR LOCAL DYNAMIC FOR SELECT v.Id FROM dbo.V AS v JOIN dbo.K AS k ON k.Id = v.Id ORDER BY v.Rank;"),
        new("keyset-without-from", Setup, "DECLARE c CURSOR LOCAL KEYSET FOR SELECT 1 AS X;", Distinct),
        new("keyset-over-string-split", Setup, "DECLARE c CURSOR LOCAL KEYSET FOR SELECT value FROM STRING_SPLIT('1,2', ',');", Distinct),
        new("dynamic-over-string-split", Setup, "DECLARE c CURSOR LOCAL DYNAMIC FOR SELECT value FROM STRING_SPLIT('1,2', ',');", Distinct),
        new("keyset-over-openjson", Setup, "DECLARE c CURSOR LOCAL KEYSET FOR SELECT [key] FROM OPENJSON('[1,2]');", Distinct),
        new("dynamic-over-generate-series", Setup, "DECLARE c CURSOR LOCAL DYNAMIC FOR SELECT value FROM GENERATE_SERIES(1, 2);", Distinct),
        new("keyset-over-values", Setup, "DECLARE c CURSOR LOCAL KEYSET FOR SELECT a FROM (VALUES (1), (2)) AS x(a);", Distinct),
        new("keyset-over-a-cte-of-string-split", Setup, "DECLARE c CURSOR LOCAL KEYSET FOR WITH q AS (SELECT value AS z FROM STRING_SPLIT('1,2', ',')) SELECT z FROM q;", Distinct),
        new("keyset-over-inserted", Setup + "\nCREATE TRIGGER dbo.TrK ON dbo.K AFTER INSERT AS BEGIN SET NOCOUNT ON; DECLARE c CURSOR LOCAL KEYSET FOR SELECT Id FROM inserted; END\nGO\n", "INSERT INTO dbo.K (Id) VALUES (10);", Distinct),
        new("keyset-over-heap", Setup, "DECLARE c CURSOR LOCAL KEYSET FOR SELECT Id FROM dbo.H;"),
    ];

    protected override IReadOnlyList<SilentCase> SilentCases { get; } =
    [
        new(new("keyset-over-join-of-keyed-tables", Setup, "DECLARE c CURSOR LOCAL KEYSET FOR SELECT a.Id FROM dbo.K AS a JOIN dbo.K AS b ON b.Id = a.Id;"), Distinct),
        new(new("dynamic-ordered-by-the-primary-key", Setup, "DECLARE c CURSOR LOCAL DYNAMIC FOR SELECT Id, Rank FROM dbo.V ORDER BY Id;"), Distinct),
        new(new("dynamic-top-hundred-percent", Setup, "DECLARE c CURSOR LOCAL DYNAMIC FOR SELECT TOP (100) PERCENT Id FROM dbo.K;"), Distinct),
        new(new("dynamic-ordered-by-a-column-the-filter-fixes", Setup, "DECLARE c CURSOR LOCAL DYNAMIC FOR SELECT Id, Rank FROM dbo.V WHERE Rank = 1 ORDER BY Rank;"), Distinct),
        new(new("dynamic-ordered-on-a-row-the-key-pins", Setup, "DECLARE c CURSOR LOCAL DYNAMIC FOR SELECT Id, Rank FROM dbo.V WHERE Id = 1 ORDER BY Rank;"), Distinct),
        new(new("dynamic-join-ordered-by-a-key-column", Setup, "DECLARE c CURSOR LOCAL DYNAMIC FOR SELECT v.Id FROM dbo.V AS v JOIN dbo.K AS k ON k.Id = v.Id ORDER BY v.Id;"), Distinct),
        new(new("keyset-over-primary-key", Setup, "DECLARE c CURSOR LOCAL KEYSET FOR SELECT Id FROM dbo.K;"), Distinct),
        new(new("keyset-with-aggregate-in-subquery", Setup, "DECLARE c CURSOR LOCAL KEYSET FOR SELECT Id, (SELECT MAX(Id) FROM dbo.H) AS M FROM dbo.K;"), Distinct),
    ];
}
