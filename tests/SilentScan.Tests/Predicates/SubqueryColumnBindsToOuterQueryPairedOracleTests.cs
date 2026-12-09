using SilentScan.Core.Predicates;
using SilentScan.Tests.Support;

namespace SilentScan.Tests.Predicates;

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.ControlFlowRiskSubqueryColumnBindsToOuterQueryRuleId)]
public sealed class SubqueryColumnBindsToOuterQueryPairedOracleTests : RuleOracle
{
    private const string InMissingColumn = "in-subquery-selects-a-column-its-table-lacks";

    private const string Statement = "EXEC dbo.P;";

    protected override IReadOnlyList<Func<IFinding, IFinding>> ClaimMutations { get; } =
    [
        finding => ((ControlFlowRiskFinding)finding) with { SourcePath = "dbo.Other" },
        finding => ((ControlFlowRiskFinding)finding) with { RewritableFragmentText = "SELECT Never FROM dbo.Nothing" },
    ];

    protected override IReadOnlyList<OracleCase> FiringCases { get; } =
    [
        new(InMissingColumn, Module("SELECT Id FROM dbo.Parent WHERE Id IN (SELECT Id FROM dbo.Child)"), Statement),
        new("not-in-subquery-selects-a-column-its-table-lacks", Module("SELECT Id FROM dbo.Parent WHERE Id NOT IN (SELECT Id FROM dbo.Child)"), Statement),
        new("any-subquery-selects-a-column-its-table-lacks", Module("SELECT Id FROM dbo.Parent WHERE Id = ANY (SELECT Id FROM dbo.Child)"), Statement),
        new("aliased-inner-source", Module("SELECT Id FROM dbo.Parent WHERE Id IN (SELECT Id FROM dbo.Child AS c)"), Statement),
        new("scalar-subquery-selects-a-column-its-table-lacks", Module("SELECT (SELECT Id FROM dbo.Child) AS V FROM dbo.Parent"), Statement),
        new("update-value-selects-a-column-its-table-lacks", Module("UPDATE p SET G = (SELECT Id FROM dbo.Child) FROM dbo.Parent AS p;\nSELECT G FROM dbo.Parent"), Statement),
    ];

    protected override IReadOnlyList<SilentCase> SilentCases { get; } =
    [
        new(new("subquery-selects-its-own-column", Module("SELECT Id FROM dbo.Parent WHERE Id IN (SELECT K FROM dbo.Child)"), Statement), InMissingColumn, OwnSetup: true),
        new(new("subquery-qualifies-its-own-column", Module("SELECT Id FROM dbo.Parent WHERE Id IN (SELECT c.K FROM dbo.Child AS c)"), Statement), InMissingColumn, OwnSetup: true),
        new(new("exists-with-an-outer-reference", Module("SELECT Id FROM dbo.Parent AS p WHERE EXISTS (SELECT 1 FROM dbo.Child WHERE K = p.Id)"), Statement), InMissingColumn, OwnSetup: true),
        new(new("subquery-without-a-from-clause", Module("SELECT Id FROM dbo.Parent WHERE Id IN (SELECT Id)"), Statement), InMissingColumn, OwnSetup: true),
    ];

    private static string Module(string query) =>
        "CREATE TABLE dbo.Parent (Id INT NOT NULL, G INT NULL);\nGO\nCREATE TABLE dbo.Child (K INT NOT NULL);\nGO\n"
        + "INSERT INTO dbo.Parent (Id) VALUES (1), (2), (3);\nINSERT INTO dbo.Child (K) VALUES (1);\nGO\n"
        + $"CREATE PROCEDURE dbo.P AS BEGIN\n{query};\nEND\nGO\n";
}
