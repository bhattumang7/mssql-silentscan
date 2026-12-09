using SilentScan.Core.Predicates;
using SilentScan.Tests.Support;

namespace SilentScan.Tests.Predicates;

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.ControlFlowRiskRandSameForEveryRowRuleId)]
public sealed class RandSameForEveryRowPairedOracleTests : RuleOracle
{
    private const string Selected = "rand-in-select-list";

    private const string Statement = "EXEC dbo.P;";

    private const string Distinct = "SELECT COUNT(DISTINCT V) AS C FROM (SELECT RAND() AS V FROM dbo.T) AS q;";

    protected override IReadOnlyList<Func<IFinding, IFinding>> ClaimMutations { get; } =
    [
        finding => ((ControlFlowRiskFinding)finding) with { SourcePath = "dbo.Other" },
        finding => ((ControlFlowRiskFinding)finding) with { RewritableFragmentText = "NeverWritten()" },
    ];

    protected override IReadOnlyList<OracleCase> FiringCases { get; } =
    [
        new("ordered-by-rand", Module("SELECT CASE WHEN SUM(CASE WHEN I <= 500 THEN 1 ELSE 0 END) = 500 THEN 1 ELSE 0 END AS C FROM (SELECT TOP (500) I FROM dbo.T ORDER BY RAND()) AS q;"), Statement),
        new(Selected, Module(Distinct), Statement),
        new("rand-written-to-every-row", Module("UPDATE dbo.T SET V = RAND();\nSELECT COUNT(DISTINCT V) AS C FROM dbo.T;"), Statement),
    ];

    protected override IReadOnlyList<SilentCase> SilentCases { get; } =
    [
        new(new("rand-seeded-per-row", Module("SELECT COUNT(DISTINCT V) AS C FROM (SELECT RAND(CHECKSUM(NEWID())) AS V FROM dbo.T) AS q;"), Statement), Selected, OwnSetup: true),
    ];

    private static string Module(string body) =>
        "CREATE TABLE dbo.T (I INT NOT NULL PRIMARY KEY, V FLOAT NULL);\nGO\n"
        + "INSERT INTO dbo.T (I) SELECT TOP (1000) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) FROM sys.all_columns;\nGO\n"
        + $"CREATE PROCEDURE dbo.P AS BEGIN\n{body}\nEND\nGO\n";
}
