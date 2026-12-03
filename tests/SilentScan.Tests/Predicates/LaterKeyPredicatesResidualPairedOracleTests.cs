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

    private static readonly string Mixed = SetupWith("CREATE INDEX IX_T ON dbo.T (A ASC, B DESC, C ASC)");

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
    ];
}
