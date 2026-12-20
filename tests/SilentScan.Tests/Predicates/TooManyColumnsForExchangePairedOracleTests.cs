using SilentScan.Core.Predicates;
using SilentScan.Tests.Support;

namespace SilentScan.Tests.Predicates;

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.ForcedSerialTooManyColumnsForExchangeRuleId)]
public sealed class TooManyColumnsForExchangePairedOracleTests : RuleOracle
{
    private const string Fired = "sorted-result-over-2046-columns";

    private const string Statement = "EXEC dbo.P;";

    protected override IReadOnlyList<Func<IFinding, IFinding>> ClaimMutations { get; } =
    [
        finding => ((ForcedSerialFinding)finding) with { DetailText = null },
    ];

    protected override IReadOnlyList<OracleCase> FiringCases { get; } =
    [
        new(Fired, Module("a.*, b.*, c.*"), Statement),
        new("unsorted-result", Module("a.*, b.*, c.*").Replace(" ORDER BY a.V1 + 0", string.Empty, StringComparison.Ordinal), Statement, Fired),
        new("limited-result", Module("TOP (100) a.*, b.*, c.*"), Statement, Fired),
    ];

    protected override IReadOnlyList<SilentCase> SilentCases { get; } =
    [
        new(new("sorted-result-within-2046-columns", Module("a.*, b.*"), Statement), Fired, OwnSetup: true),
    ];

    private static string Module(string columns) =>
        string.Concat(Table("A"), Table("B"), Table("C"))
        + "CREATE PROCEDURE dbo.P AS BEGIN\nSELECT " + columns
        + " FROM dbo.A AS a JOIN dbo.B AS b ON b.Id = a.Id JOIN dbo.C AS c ON c.Id = a.Id ORDER BY a.V1 + 0 OPTION (USE HINT('ENABLE_PARALLEL_PLAN_PREFERENCE'));\nEND\nGO\n";

    private static string Table(string name) =>
        "CREATE TABLE dbo." + name + " (Id INT NOT NULL, " + string.Join(", ", Enumerable.Range(1, 1000).Select(i => "V" + i + " TINYINT NOT NULL DEFAULT 1")) + ");\nGO\n"
        + "INSERT INTO dbo." + name + " (Id) SELECT TOP (3000) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) FROM sys.all_objects x CROSS JOIN sys.all_objects y;\nGO\n";
}
