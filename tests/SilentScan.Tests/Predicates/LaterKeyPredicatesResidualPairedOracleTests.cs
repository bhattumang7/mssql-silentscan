using SilentScan.Core.Predicates;
using SilentScan.Tests.Support;

namespace SilentScan.Tests.Predicates;

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.LaterKeyPredicatesResidualRuleId)]
public sealed class LaterKeyPredicatesResidualPairedOracleTests : RuleOracle
{
    private const string OppositeDirection = "opposite-direction-after-point-list";

    private const string AfterRange = "predicate-after-range-column";

    private static readonly string[] SeekCap = [.. Enumerable.Range(1, 9).Select(n => n.ToString(System.Globalization.CultureInfo.InvariantCulture))];

    private static string SetupWith(params string[] indexes) =>
        "CREATE TABLE dbo.T (Id INT NOT NULL PRIMARY KEY CLUSTERED, A INT NOT NULL, B INT NOT NULL, C INT NOT NULL, D INT NOT NULL, Pad CHAR(100) NOT NULL DEFAULT 'x');\nGO\n"
        + string.Concat(indexes.Select(index => index + ";\nGO\n"))
        + """
          INSERT INTO dbo.T (Id, A, B, C, D)
          SELECT n, n % 100, (n / 100) % 100, (n / 7) % 50, n % 11
          FROM (SELECT TOP (60000) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS n FROM sys.all_objects a CROSS JOIN sys.all_objects b) x;
          UPDATE STATISTICS dbo.T WITH FULLSCAN;
          GO
          """;

    private static string NullableSetupWith(string aValue, string index) =>
        "CREATE TABLE dbo.T (Id INT NOT NULL PRIMARY KEY CLUSTERED, A INT NULL, B INT NULL, C INT NULL, S VARCHAR(20) NULL, Pad CHAR(100) NOT NULL DEFAULT 'x');\nGO\n"
        + index + ";\nGO\n"
        + $"""
          INSERT INTO dbo.T (Id, A, B, C, S)
          SELECT n, {aValue}, (n / 100) % 100, (n / 7) % 50, CASE WHEN n % 17 = 0 THEN NULL ELSE 'k' + CAST(n % 500 AS VARCHAR(10)) END
          FROM (SELECT TOP (30000) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS n FROM sys.all_objects a CROSS JOIN sys.all_objects b) x;
          UPDATE STATISTICS dbo.T WITH FULLSCAN;
          GO
          """;

    private static readonly string DenseNulls = NullableSetupWith("CASE WHEN n % 5 = 0 THEN NULL ELSE n % 100 END", "CREATE INDEX IX_T ON dbo.T (A, C, B)");

    private static readonly string SparseValues = NullableSetupWith("CASE WHEN n % 100 = 0 THEN n % 7 ELSE NULL END", "CREATE INDEX IX_T ON dbo.T (A, B, C)");

    private static readonly string Text = NullableSetupWith("n % 100", "CREATE INDEX IX_T ON dbo.T (S, B)");

    private static readonly string Mixed =SetupWith("CREATE INDEX IX_T ON dbo.T (A ASC, B DESC, C ASC)");

    private static readonly string Ascending = SetupWith("CREATE INDEX IX_T ON dbo.T (A, B, C)");

    private static readonly string WithAlternative = SetupWith("CREATE INDEX IX_T ON dbo.T (A ASC, B DESC, C ASC)", "CREATE INDEX IX_T_Ascending ON dbo.T (A, B, C)");

    private static readonly string Wide = SetupWith("CREATE INDEX IX_T ON dbo.T (A, B, C, D)");

    protected override IReadOnlyList<Func<IFinding, IFinding>> ClaimMutations { get; } =
    [
        finding => ((LaterKeyPredicatesResidualFinding)finding) with { ResidualColumnNames = ["C"] },
        finding => ((LaterKeyPredicatesResidualFinding)finding) with { TableQualifiedName = "dbo.Other" },
    ];

    protected override IReadOnlyList<OracleCase> FiringCases { get; } =
    [
        new(OppositeDirection, Mixed, "SELECT Id FROM dbo.T WHERE A IN (1, 2) AND B > 5;"),
        new(AfterRange, Ascending, "SELECT Id FROM dbo.T WHERE A > 90 AND B = 5;"),
        new("is-null-is-an-equality-before-a-range", DenseNulls, "SELECT Id FROM dbo.T WHERE A IS NULL AND C > 40 AND B = 5;", AfterRange),
        new("null-safe-equality-is-an-equality-before-a-range", DenseNulls + "\nCREATE PROCEDURE dbo.P @x INT AS BEGIN SELECT Id FROM dbo.T WHERE (A = @x OR (A IS NULL AND @x IS NULL)) AND C > 40 AND B = 5; END\nGO\n", "EXEC dbo.P 5;", AfterRange),
        new("is-not-null-is-a-range", SparseValues, "SELECT Id FROM dbo.T WHERE A IS NOT NULL AND B = 5;", AfterRange),
        new("like-without-a-wildcard-is-a-range", Text, "SELECT Id FROM dbo.T WHERE S LIKE 'k12' AND B = 5;", AfterRange),
        new("like-with-a-literal-prefix-is-a-range", Text, "SELECT Id FROM dbo.T WHERE S LIKE 'k12%' AND B = 5;", AfterRange),
        new("like-with-a-parameter-pattern-is-a-range", Text + "\nCREATE PROCEDURE dbo.P @p VARCHAR(20) AS BEGIN SELECT Id FROM dbo.T WHERE S LIKE @p AND B = 5; END\nGO\n", "EXEC dbo.P 'k12';", AfterRange),
    ];

    protected override IReadOnlyList<SilentCase> SilentCases { get; } =
    [
        new(new("single-value-before-opposite-direction", Mixed, "SELECT Id FROM dbo.T WHERE A = 1 AND B > 5;"), OppositeDirection),
        new(new("duplicate-values-before-opposite-direction", Mixed, "SELECT Id FROM dbo.T WHERE A IN (1, 1) AND B > 5;"), OppositeDirection),
        new(new("same-direction-after-point-list", Ascending, "SELECT Id FROM dbo.T WHERE A IN (1, 2) AND B > 5;"), OppositeDirection, OwnSetup: true),
        new(new("alternative-index-seeks-the-column", WithAlternative, "SELECT Id FROM dbo.T WHERE A IN (1, 2) AND B > 5;"), OppositeDirection, OwnSetup: true),
        new(
            new(
                "point-lists-multiply-beyond-the-seek-cap",
                Wide,
                $"SELECT Id FROM dbo.T WHERE A IN ({string.Join(", ", SeekCap)}) AND B IN (1, 2, 3, 4, 5, 6, 7, 8) AND C = 1;"),
            OppositeDirection,
            OwnSetup: true),
        new(new("equality-before-range-column", Ascending, "SELECT Id FROM dbo.T WHERE A = 1 AND B > 5;"), AfterRange),
        new(new("is-null-equality-extends-the-prefix", DenseNulls, "SELECT Id FROM dbo.T WHERE A IS NULL AND C = 5;", "equality-before-range-column"), AfterRange, OwnSetup: true),
        new(new("equality-on-text-extends-the-prefix", Text, "SELECT Id FROM dbo.T WHERE S = 'k12' AND B = 5;", "equality-before-range-column"), AfterRange, OwnSetup: true),
        new(new("collation-mismatched-in-list-recollates-column", Text, "SELECT Id FROM dbo.T WHERE S IN ('k1' COLLATE Latin1_General_100_CI_AS, 'k2' COLLATE Latin1_General_100_CI_AS) AND B = 5;"), AfterRange, OwnSetup: true),
    ];
}
