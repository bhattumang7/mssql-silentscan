using SilentScan.Core.Predicates;
using SilentScan.Tests.Support;

namespace SilentScan.Tests.Predicates;

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.ControlFlowRiskOrderByNameBindsToConvertedAliasRuleId)]
public sealed class OrderByNameBindsToConvertedAliasPairedOracleTests : RuleOracle
{
    private const string DayFirst = "convert-day-first-style";

    private const string Statement = "EXEC dbo.P;";

    protected override IReadOnlyList<Func<IFinding, IFinding>> ClaimMutations { get; } =
    [
        finding => ((ControlFlowRiskFinding)finding) with { SourcePath = "dbo.Other" },
        finding => ((ControlFlowRiskFinding)finding) with { RewritableFragmentText = "Never" },
    ];

    protected override IReadOnlyList<OracleCase> FiringCases { get; } =
    [
        new(DayFirst, Module("SELECT CONVERT(varchar(10), d, 103) AS d FROM dbo.T ORDER BY d"), Statement),
        new("datetime-cast-without-style", Module("SELECT CAST(dt AS varchar(30)) AS dt FROM dbo.T ORDER BY dt"), Statement),
        new("format-day-first-pattern", Module("SELECT FORMAT(d, 'dd/MM/yyyy') AS d FROM dbo.T ORDER BY d"), Statement),
        new("number-cast-to-text", Module("SELECT CAST(n AS varchar(10)) AS n FROM dbo.T ORDER BY n"), Statement),
        new("negated-column", Module("SELECT -n AS n FROM dbo.T ORDER BY n"), Statement),
        new("top-with-descending-order", Module("SELECT TOP (1) CONVERT(varchar(10), d, 101) AS d FROM dbo.T AS t ORDER BY d DESC"), Statement),
    ];

    protected override IReadOnlyList<SilentCase> SilentCases { get; } =
    [
        new(new("order-preserving-arithmetic", Module("SELECT n + 1 AS n FROM dbo.T ORDER BY n"), Statement), DayFirst, OwnSetup: true),
        new(new("iso-year-first-style", Module("SELECT CONVERT(varchar(10), d, 23) AS d FROM dbo.T ORDER BY d"), Statement), DayFirst, OwnSetup: true),
        new(new("qualified-order-by-name", Module("SELECT CONVERT(varchar(10), d, 103) AS d FROM dbo.T AS t ORDER BY t.d"), Statement), DayFirst, OwnSetup: true),
        new(new("alias-differs-from-the-column", Module("SELECT CONVERT(varchar(10), d, 103) AS ds FROM dbo.T ORDER BY ds"), Statement), DayFirst, OwnSetup: true),
        new(new("date-cast-without-style", Module("SELECT CAST(d AS varchar(10)) AS d FROM dbo.T ORDER BY d"), Statement), DayFirst, OwnSetup: true),
        new(new("distinct-select", Module("SELECT DISTINCT CONVERT(varchar(10), d, 103) AS d FROM dbo.T ORDER BY d"), Statement), DayFirst, OwnSetup: true),
    ];

    private static string Module(string query) =>
        "CREATE TABLE dbo.T (Id INT NOT NULL, d DATE NOT NULL, dt DATETIME NOT NULL, n INT NOT NULL);\nGO\n"
        + "INSERT INTO dbo.T (Id, d, dt, n) VALUES (1, '2024-01-05', '2024-01-05T15:00:00', 5), (2, '2024-02-01', '2024-02-01T09:30:00', 10), (3, '2023-12-31', '2023-12-31T21:45:00', 2), (4, '2024-01-15', '2024-01-15T03:15:00', 7);\nGO\n"
        + $"CREATE PROCEDURE dbo.P AS BEGIN\n{query};\nEND\nGO\n";
}
