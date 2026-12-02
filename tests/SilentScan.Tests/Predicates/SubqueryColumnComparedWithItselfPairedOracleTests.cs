using SilentScan.Core.Predicates;
using SilentScan.Tests.Support;

namespace SilentScan.Tests.Predicates;

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.ControlFlowRiskSubqueryColumnComparedWithItselfRuleId)]
public sealed class SubqueryColumnComparedWithItselfPairedOracleTests : RuleOracle
{
    private const string Exists = "exists-compares-inner-column-with-itself";

    private const string Statement = "EXEC dbo.P;";

    protected override IReadOnlyList<Func<IFinding, IFinding>> ClaimMutations { get; } =
    [
        finding => ((ControlFlowRiskFinding)finding) with { SourcePath = "dbo.Other" },
        finding => ((ControlFlowRiskFinding)finding) with { RewritableFragmentText = "Never" },
    ];

    protected override IReadOnlyList<OracleCase> FiringCases { get; } =
    [
        new(Exists, Module("SELECT o.V FROM dbo.Parent AS o WHERE EXISTS (SELECT 1 FROM dbo.Child AS c WHERE c.Id = Id)"), Statement),
        new("cross-apply-compares-inner-column-with-itself", Module("SELECT o.V, x.W FROM dbo.Parent AS o CROSS APPLY (SELECT TOP (1) c.W FROM dbo.Child AS c WHERE c.Id = Id ORDER BY c.W) AS x"), Statement),
        new("scalar-subquery-compares-inner-column-with-itself", Module("SELECT o.V, (SELECT MAX(c.W) FROM dbo.Child AS c WHERE c.Id = Id) AS M FROM dbo.Parent AS o"), Statement),
        new("not-equal-compares-inner-column-with-itself", Module("SELECT o.V FROM dbo.Parent AS o WHERE EXISTS (SELECT 1 FROM dbo.Child AS c WHERE c.Id <> Id)"), Statement),
    ];

    protected override IReadOnlyList<SilentCase> SilentCases { get; } =
    [
        new(new("enclosing-column-qualified", Module("SELECT o.V FROM dbo.Parent AS o WHERE EXISTS (SELECT 1 FROM dbo.Child AS c WHERE c.Id = o.Id)"), Statement), Exists, OwnSetup: true),
        new(new("enclosing-column-on-the-left", Module("SELECT op.V FROM dbo.Parent AS op WHERE EXISTS (SELECT 1 FROM dbo.Child AS c WHERE op.Id = Id)"), Statement), Exists, OwnSetup: true),
        new(new("enclosing-query-lacks-the-name", Module("SELECT o.V FROM dbo.Parent AS o WHERE EXISTS (SELECT 1 FROM dbo.Child AS c WHERE c.W = W)"), Statement), Exists, OwnSetup: true),
        new(new("both-operands-bare", Module("SELECT o.V FROM dbo.Parent AS o WHERE EXISTS (SELECT 1 FROM dbo.Child AS c WHERE Id = Id)"), Statement), Exists, OwnSetup: true),
    ];

    private static string Module(string query) =>
        "CREATE TABLE dbo.Parent (Id INT NOT NULL, V INT NOT NULL);\nGO\nCREATE TABLE dbo.Child (Id INT NOT NULL, ParentId INT NOT NULL, W INT NOT NULL);\nGO\n"
        + "INSERT INTO dbo.Parent (Id, V) VALUES (1, 8), (2, 20), (3, 7), (4, 40);\nINSERT INTO dbo.Child (Id, ParentId, W) VALUES (2, 2, 7), (3, 3, 8);\nGO\n"
        + $"CREATE PROCEDURE dbo.P AS BEGIN\n{query};\nEND\nGO\n";
}
