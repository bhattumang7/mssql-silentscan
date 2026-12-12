using SilentScan.Core.Predicates;
using SilentScan.Tests.Support;

namespace SilentScan.Tests.Predicates;

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.FilteredIndexParameterMismatchRuleId)]
public sealed class FilteredIndexParameterMismatchPairedOracleTests : RuleOracle
{
    private const string Base = """
        CREATE TABLE dbo.Orders (Id INT NOT NULL PRIMARY KEY, Status INT NOT NULL, CustomerId INT NOT NULL, Pad CHAR(100) NOT NULL DEFAULT 'x');
        GO
        INSERT INTO dbo.Orders (Id, Status, CustomerId)
        SELECT TOP (60000) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)), CASE WHEN ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) % 500 = 0 THEN 1 ELSE 0 END, ROW_NUMBER() OVER (ORDER BY (SELECT NULL))
        FROM sys.all_objects a CROSS JOIN sys.all_objects b;
        CREATE INDEX IX_Orders_Open ON dbo.Orders (CustomerId) WHERE Status = 1;
        GO
        """;

    private const string Wide = """
        CREATE TABLE dbo.Orders (Id INT NOT NULL PRIMARY KEY, Status INT NOT NULL, Score INT NULL, Opt INT NULL, Tag VARCHAR(10) NOT NULL, CustomerId INT NOT NULL, Pad CHAR(100) NOT NULL DEFAULT 'x');
        CREATE TABLE dbo.Peers (Id INT NOT NULL PRIMARY KEY);
        GO
        WITH n AS (SELECT TOP (60000) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS k FROM sys.all_objects a CROSS JOIN sys.all_objects b)
        INSERT INTO dbo.Orders (Id, Status, Score, Opt, Tag, CustomerId)
        SELECT k, CASE WHEN k % 500 = 0 THEN 1 ELSE 0 END, k % 1000, CASE WHEN k % 500 = 0 THEN k END,
            CASE WHEN k % 1000 = 0 THEN 'A' WHEN k % 1000 = 1 THEN 'B' ELSE 'Z' END, k
        FROM n;
        INSERT INTO dbo.Peers (Id) SELECT Id FROM dbo.Orders;
        GO
        """;

    private const string Parameterized = Base + "\nCREATE PROCEDURE dbo.P @s INT AS SELECT CustomerId FROM dbo.Orders WHERE Status = @s;\nGO\n";

    private const string Recompiled = Base + "\nCREATE PROCEDURE dbo.P @s INT AS SELECT CustomerId FROM dbo.Orders WHERE Status = @s OPTION (RECOMPILE);\nGO\n";

    private const string ProcedureRecompiled = Base + "\nCREATE PROCEDURE dbo.P @s INT WITH RECOMPILE AS SELECT CustomerId FROM dbo.Orders WHERE Status = @s;\nGO\n";

    private const string Mismatch = "parameter-against-a-filtered-index-literal";

    private const string Statement = "EXEC dbo.P @s = 1;";

    private const string RangeIndex = "CREATE INDEX IX_W ON dbo.Orders (CustomerId) INCLUDE (Score) WHERE Score > 990;";

    private static string WideSetup(string index, string parameterType, string query, string after = "") =>
        Wide + "\n" + index + "\nGO\nCREATE PROCEDURE dbo.P @s " + parameterType + " AS " + query + "\nGO\n" + after;

    private static string Select(string predicate) => "SELECT CustomerId FROM dbo.Orders " + predicate + ";";

    protected override IReadOnlyList<Func<IFinding, IFinding>> ClaimMutations { get; } =
    [
        finding => ((FilteredIndexParameterMismatchFinding)finding) with { SourcePath = "dbo.Other" },
        finding => ((FilteredIndexParameterMismatchFinding)finding) with { VariableName = "@missing" },
    ];

    protected override IReadOnlyList<OracleCase> FiringCases { get; } =
    [
        new(Mismatch, Parameterized, Statement),
        new("procedure-with-recompile", ProcedureRecompiled, Statement),
        new(
            "parameter-against-a-filtered-index-range",
            WideSetup(RangeIndex, "INT", Select("WHERE Score > @s")),
            "EXEC dbo.P @s = 995;"),
        new(
            "parameter-against-a-filtered-index-value-list",
            WideSetup("CREATE INDEX IX_W ON dbo.Orders (CustomerId) INCLUDE (Tag) WHERE Tag IN ('A', 'B');", "VARCHAR(10)", Select("WHERE Tag = @s")),
            "EXEC dbo.P @s = 'A';"),
        new(
            "parameter-against-a-filtered-index-inequality",
            WideSetup("CREATE INDEX IX_W ON dbo.Orders (CustomerId) INCLUDE (Status) WHERE Status <> 0;", "INT", Select("WHERE Status = @s")),
            Statement),
        new(
            "parameter-against-a-filtered-columnstore-index",
            WideSetup("CREATE NONCLUSTERED COLUMNSTORE INDEX IX_W ON dbo.Orders (CustomerId, Status) WHERE Status = 1;", "INT", Select("WHERE Status = @s")),
            Statement),
        new(
            "parameter-against-a-filtered-index-conjunction",
            WideSetup("CREATE INDEX IX_W ON dbo.Orders (CustomerId) INCLUDE (Status, Opt) WHERE Status = 1 AND Opt IS NOT NULL;", "INT", Select("WHERE Status = @s AND Opt = 500")),
            Statement),
        new(
            "like-prefix-alongside-parameter",
            WideSetup("CREATE INDEX IX_W ON dbo.Orders (CustomerId) INCLUDE (Status, Tag) WHERE Status = 1;", "INT", Select("WHERE Tag LIKE 'A%' AND Status = @s")),
            Statement),
        new(
            "is-not-distinct-from-alongside-parameter",
            WideSetup("CREATE INDEX IX_W ON dbo.Orders (CustomerId) INCLUDE (Status, Score) WHERE Status = 1;", "INT", Select("WHERE Score IS NOT DISTINCT FROM 995 AND Status = @s")),
            Statement),
    ];

    protected override IReadOnlyList<SilentCase> SilentCases { get; } =
    [
        new(new("statement-with-option-recompile", Recompiled, Statement), Mismatch, OwnSetup: true),
        new(
            new(
                "range-implied-by-a-literal-conjunct",
                WideSetup(RangeIndex, "INT", Select("WHERE Score > @s AND Score > 995")),
                "EXEC dbo.P @s = 995;",
                Proves: "filtered-index-implied-by-another-conjunct"),
            "parameter-against-a-filtered-index-range",
            OwnSetup: true),
        new(
            new(
                "not-null-filter-met-by-the-parameter-comparison",
                WideSetup("CREATE INDEX IX_W ON dbo.Orders (CustomerId) INCLUDE (Opt) WHERE Opt IS NOT NULL;", "INT", Select("WHERE Opt = @s")),
                "EXEC dbo.P @s = 500;",
                Proves: "filtered-index-needs-only-not-null"),
            "parameter-against-a-filtered-index-range",
            OwnSetup: true),
        new(
            new(
                "range-implied-by-a-join-condition",
                WideSetup(
                    RangeIndex,
                    "INT",
                    "SELECT o.CustomerId FROM dbo.Orders AS o JOIN dbo.Peers AS p ON p.Id = o.Id AND o.Score > 995 WHERE o.Score > @s;"),
                "EXEC dbo.P @s = 995;",
                Proves: "filtered-index-implied-by-join-condition"),
            "parameter-against-a-filtered-index-range",
            OwnSetup: true),
        new(
            new(
                "range-on-a-disabled-index",
                WideSetup(RangeIndex, "INT", Select("WHERE Score > @s"), "ALTER INDEX IX_W ON dbo.Orders DISABLE;\nGO\n"),
                "EXEC dbo.P @s = 995;",
                Proves: "filtered-index-disabled"),
            "parameter-against-a-filtered-index-range",
            OwnSetup: true),
        new(
            new(
                "another-filter-column-left-unconstrained",
                WideSetup("CREATE INDEX IX_W ON dbo.Orders (CustomerId) INCLUDE (Status, Opt) WHERE Status = 1 AND Opt IS NOT NULL;", "INT", Select("WHERE Status = @s")),
                Statement,
                Proves: "filtered-index-column-not-constrained"),
            "parameter-against-a-filtered-index-conjunction",
            OwnSetup: true),
    ];
}
