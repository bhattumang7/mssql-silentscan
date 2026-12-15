using SilentScan.Core.Predicates;
using SilentScan.Tests.Support;

namespace SilentScan.Tests.Predicates;

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.OrderByCollationTertiaryKeyRuleId)]
public sealed class OrderByCollationTertiaryKeyPairedOracleTests : RuleOracle
{
    private const string TopOrdered = "top-ordered";

    private const string Setup = """
        CREATE TABLE dbo.T
        (
            Id INT NOT NULL PRIMARY KEY,
            G VARCHAR(20) COLLATE SQL_Latin1_General_Pref_CP1_CI_AS NOT NULL,
            F CHAR(10) COLLATE SQL_Latin1_General_Pref_CP1_CI_AS NOT NULL,
            N NVARCHAR(20) COLLATE SQL_Latin1_General_Pref_CP1_CI_AS NOT NULL,
            U VARCHAR(20) COLLATE SQL_Latin1_General_Pref_CP1_CI_AS NOT NULL
        );
        GO
        CREATE INDEX IX_T_G ON dbo.T (G);
        CREATE INDEX IX_T_F ON dbo.T (F);
        CREATE INDEX IX_T_N ON dbo.T (N);
        GO
        INSERT INTO dbo.T (Id, G, F, N, U)
        SELECT TOP (3000) ROW_NUMBER() OVER (ORDER BY (SELECT 1)),
            CONVERT(VARCHAR(20), ABS(CHECKSUM(NEWID())) % 100000), CONVERT(VARCHAR(10), ABS(CHECKSUM(NEWID())) % 100000),
            CONVERT(NVARCHAR(20), ABS(CHECKSUM(NEWID())) % 100000), CONVERT(VARCHAR(20), ABS(CHECKSUM(NEWID())) % 100000)
        FROM sys.all_columns AS x CROSS JOIN sys.all_columns AS y;
        GO
        """;

    protected override IReadOnlyList<string> ScannerOnlyForms => [StatementForms.Procedure, StatementForms.View];

    protected override IReadOnlyList<Func<IFinding, IFinding>> ClaimMutations { get; } =
    [
        finding => ((OrderByCollationTertiaryKeyFinding)finding) with { TableQualifiedName = "dbo.Other" },
        finding => ((OrderByCollationTertiaryKeyFinding)finding) with { ColumnName = "N" },
    ];

    protected override IReadOnlyList<OracleCase> FiringCases { get; } =
    [
        new(TopOrdered, Setup, "SELECT TOP (5) G FROM dbo.T ORDER BY G;"),
        new("descending", Setup, "SELECT TOP (5) G FROM dbo.T ORDER BY G DESC;", TopOrdered),
        new("char-column", Setup, "SELECT TOP (5) F FROM dbo.T ORDER BY F;", TopOrdered),
        new("equality-on-the-key", Setup, "SELECT TOP (5) G FROM dbo.T WHERE G = 'x' ORDER BY G;", TopOrdered),
    ];

    protected override IReadOnlyList<SilentCase> SilentCases { get; } =
    [
        new(new("distinct", Setup, "SELECT DISTINCT TOP (5) G FROM dbo.T ORDER BY G;"), TopOrdered),
        new(new("national-column", Setup, "SELECT TOP (5) N FROM dbo.T ORDER BY N;"), TopOrdered),
        new(new("explicit-collation", Setup, "SELECT TOP (5) G FROM dbo.T ORDER BY G COLLATE SQL_Latin1_General_CP1_CI_AS;"), TopOrdered),
        new(
            new("no-index-on-the-key", Setup, "SELECT TOP (5) U FROM dbo.T ORDER BY U;"),
            TopOrdered,
            Differing: finding => ((OrderByCollationTertiaryKeyFinding)finding) with { ColumnName = "U" }),
    ];
}
