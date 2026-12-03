using System.Xml.Linq;
using SilentScan.Core.Predicates;
using SilentScan.Tests.Support;
using SilentScan.Verify;

namespace SilentScan.Tests.Predicates;

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.LaterKeyPredicatesResidualRuleId)]
public abstract class SeekPrefixEngineFactOracleTests : OracleTestFixture
{
    private const string Mixed = "dbo.PfxMixed";

    private const string Ascending = "dbo.PfxAsc";

    private const string Tail = "dbo.PfxTail";

    private const string Wide = "dbo.PfxWide";

    private const string Descending = "dbo.PfxDesc";

    private static readonly string[] Tables = [Mixed, Ascending, Tail, Wide, Descending];

    protected override string Ddl =>
        "CREATE TABLE dbo.PfxMixed (Id INT NOT NULL PRIMARY KEY CLUSTERED, A INT NOT NULL, B INT NOT NULL, C INT NOT NULL, D INT NOT NULL, Pad CHAR(100) NOT NULL DEFAULT 'x');\nGO\n"
        + "CREATE INDEX IX_PfxMixed ON dbo.PfxMixed (A ASC, B DESC, C ASC);\nGO\n"
        + "CREATE TABLE dbo.PfxAsc (Id INT NOT NULL PRIMARY KEY CLUSTERED, A INT NOT NULL, B INT NOT NULL, C INT NOT NULL, D INT NOT NULL, Pad CHAR(100) NOT NULL DEFAULT 'x');\nGO\n"
        + "CREATE INDEX IX_PfxAsc ON dbo.PfxAsc (A, B, C);\nGO\n"
        + "CREATE TABLE dbo.PfxTail (Id INT NOT NULL PRIMARY KEY CLUSTERED, A INT NOT NULL, B INT NOT NULL, C INT NOT NULL, D INT NOT NULL, Pad CHAR(100) NOT NULL DEFAULT 'x');\nGO\n"
        + "CREATE INDEX IX_PfxTail ON dbo.PfxTail (A ASC, B ASC, C DESC);\nGO\n"
        + "CREATE TABLE dbo.PfxWide (Id INT NOT NULL PRIMARY KEY CLUSTERED, A INT NOT NULL, B INT NOT NULL, C INT NOT NULL, D INT NOT NULL, Pad CHAR(100) NOT NULL DEFAULT 'x');\nGO\n"
        + "CREATE INDEX IX_PfxWide ON dbo.PfxWide (A, B, C, D);\nGO\n"
        + "CREATE TABLE dbo.PfxDesc (Id INT NOT NULL PRIMARY KEY CLUSTERED, A INT NOT NULL, B INT NOT NULL, C INT NOT NULL, D INT NOT NULL, Pad CHAR(100) NOT NULL DEFAULT 'x');\nGO\n"
        + "CREATE INDEX IX_PfxDesc ON dbo.PfxDesc (A DESC, B DESC, C DESC);\nGO\n";

    protected override async Task SeedAsync()
    {
        foreach (var table in Tables)
        {
            await ExecuteAsync(
                $"""
                INSERT INTO {table} (Id, A, B, C, D)
                SELECT n, n % 100, (n / 100) % 100, (n / 7) % 50, n % 11
                FROM (SELECT TOP (60000) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS n FROM sys.all_objects a CROSS JOIN sys.all_objects b) x;
                UPDATE STATISTICS {table} WITH FULLSCAN;
                """);
        }
    }

    public sealed record Shape(string Name, string Table, string Where, string Seeks, string Residual, string Declare = "");

    private static string List(int from, int to) => string.Join(", ", Enumerable.Range(from, to - from + 1));

    private static readonly Shape[] AllShapes =
    [
            new("opposite-direction-after-point-list", Mixed, "A IN (1, 2) AND B > 5", "A", "B"),
            new("opposite-direction-equality", Mixed, "A IN (1, 2) AND B = 5", "A", "B"),
            new("opposite-direction-with-all-ascending-control", Ascending, "A IN (1, 2) AND B > 5", "A,B", ""),
            new("opposite-direction-equality-all-ascending-control", Ascending, "A IN (1, 2) AND B = 5", "A,B", ""),
            new("single-equality-before-opposite-direction", Mixed, "A = 1 AND B > 5", "A,B", ""),
            new("duplicate-point-values-before-opposite-direction", Mixed, "A IN (1, 1) AND B > 5", "A,B", ""),
            new("single-value-in-before-opposite-direction", Mixed, "A IN (1) AND B > 5", "A,B", ""),
            new("or-of-equalities-before-opposite-direction", Mixed, "(A = 1 OR A = 2) AND B > 5", "A", "B"),
            new("opposite-direction-after-equality-and-point-list", Tail, "A IN (1, 2) AND B = 5 AND C = 7", "A,B", "C"),
            new("opposite-direction-after-point-list-then-range", Tail, "A IN (1, 2) AND B > 5 AND C = 7", "A,B", "C"),
            new("direction-change-after-a-point-list-on-a-later-column", Mixed, "A = 1 AND B IN (5, 6) AND C = 7", "A,B", "C"),
            new("point-list-on-the-opposite-direction-column", Mixed, "A = 1 AND B IN (5, 6)", "A,B", ""),
            new("point-list-then-same-direction-point-list", Ascending, "A IN (1, 2) AND B IN (5, 6) AND C = 7", "A,B,C", ""),
            new("equality-after-range", Ascending, "A > 90 AND B = 5", "A", "B"),
            new("equality-after-range-with-later-equality", Wide, "A = 1 AND B > 5 AND C = 7 AND D = 3", "A,B", "C,D"),
            new("point-list-after-range", Wide, "A > 90 AND B IN (5, 6)", "A", "B"),
            new("equality-before-range", Ascending, "A = 1 AND B > 5", "A,B", ""),
            new("range-then-no-later-predicate", Wide, "A > 90 AND D = 3", "A", "D"),
            new("point-list-product-at-cap", Wide, $"A IN ({List(1, 8)}) AND B IN ({List(1, 8)}) AND C = 1", "A,B,C", ""),
            new("point-list-product-above-cap", Wide, $"A IN ({List(1, 9)}) AND B IN ({List(1, 8)}) AND C = 1", "A", "B,C"),
            new("all-descending-point-list", Descending, "A IN (1, 2) AND B > 5", "A,B", ""),
            new("variables-in-a-list-before-opposite-direction", Mixed, "A IN (@a, @b) AND B > 5", "A", "B", "DECLARE @a INT = 1, @b INT = 1;\n"),
            new("variable-equality-after-variable-range", Ascending, "A > @low AND B = @kind", "A", "B", "DECLARE @low INT = 90, @kind INT = 5;\n"),
            new("equality-after-range-separated-by-a-column-without-a-predicate", Wide, "A > 90 AND C = 7", "A", "C"),
            new("equality-after-both-bounds-of-a-range", Ascending, "A BETWEEN 90 AND 95 AND B = 5", "A,B", "B"),
    ];

    public static TheoryData<string> Shapes() => [.. AllShapes.Select(shape => shape.Name)];

    private static readonly Dictionary<string, Shape> ShapesByName = AllShapes.ToDictionary(shape => shape.Name, StringComparer.Ordinal);

    [Theory]
    [MemberData(nameof(Shapes))]
    public async Task ThePlanSeeksExactlyTheColumnsTheWalkAccepts_AndLeavesTheRestAsResidualPredicates(string name)
    {
        var shape = ShapesByName[name];
        var plan = XDocument.Parse(await CaptureActualPlanAsync($"{shape.Declare}SELECT Id FROM {shape.Table} WHERE {shape.Where};"));

        var (seeks, residual) = SeekAndResidual(plan, shape.Table);

        Assert.Equal((shape.Seeks, shape.Residual), (seeks, residual));
    }

    private static (string Seeks, string Residual) SeekAndResidual(XDocument plan, string table)
    {
        XNamespace ns = ShowPlan.Ns;
        var bare = table[(table.IndexOf('.', StringComparison.Ordinal) + 1)..];
        var scan = plan.Descendants(ns + "IndexScan")
            .Single(element => element.Elements(ns + "Object").Any(o => string.Equals(((string?)o.Attribute("Table"))?.Trim('[', ']'), bare, StringComparison.OrdinalIgnoreCase))
                && (string?)element.Attribute("Lookup") is null);
        var seeks = scan.Elements(ns + "SeekPredicates").Descendants(ns + "RangeColumns").Descendants(ns + "ColumnReference")
            .Select(c => ((string)c.Attribute("Column")!).Trim('[', ']')).Distinct().OrderBy(c => c, StringComparer.Ordinal);
        var residual = scan.Elements(ns + "Predicate").Descendants(ns + "ColumnReference")
            .Where(c => c.Attribute("Table") is not null)
            .Select(c => ((string)c.Attribute("Column")!).Trim('[', ']')).Distinct().OrderBy(c => c, StringComparer.Ordinal);
        return (string.Join(',', seeks), string.Join(',', residual));
    }
}

public sealed class SeekPrefixEngineFactOnDockerTests : SeekPrefixEngineFactOracleTests
{
}

public sealed class SeekPrefixEngineFactOnLatestTests : SeekPrefixEngineFactOracleTests
{
    protected override SqlServerOptions Options => SqlServerOptions.LocalDockerLatest;
}
