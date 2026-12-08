using SilentScan.Core.Predicates;
using SilentScan.Tests.Support;

namespace SilentScan.Tests.Predicates;

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.ControlFlowRiskScopeIdentityAfterInsertWithoutIdentityRuleId)]
public sealed class ScopeIdentityAfterInsertWithoutIdentityPairedOracleTests : RuleOracle
{
    private const string Statement = "EXEC dbo.P;";

    protected override IReadOnlyList<Func<IFinding, IFinding>> ClaimMutations { get; } =
    [
        finding => ((ControlFlowRiskFinding)finding) with { SourcePath = "dbo.Other" },
        finding => ((ControlFlowRiskFinding)finding) with { RewritableFragmentText = "NeverWritten()" },
    ];

    protected override IReadOnlyList<OracleCase> FiringCases { get; } =
    [
        new("insert-into-a-table-without-identity", Module("INSERT INTO dbo.Plain (K) VALUES ('x');"), Statement),
        new("insert-through-an-instead-of-trigger", Module("INSERT INTO dbo.Fronted (K) VALUES ('x');"), Statement),
    ];

    protected override IReadOnlyList<SilentCase> SilentCases { get; } =
    [
        new(new("insert-into-an-identity-table", Module("INSERT INTO dbo.Keyed (K) VALUES ('x');"), Statement), "insert-into-a-table-without-identity", OwnSetup: true),
        new(new("identity-insert-after-the-plain-one", Module("INSERT INTO dbo.Plain (K) VALUES ('x'); INSERT INTO dbo.Keyed (K) VALUES ('y');"), Statement), "insert-into-a-table-without-identity", OwnSetup: true),
    ];

    private static string Module(string expression) =>
        "CREATE TABLE dbo.Audit (Id INT IDENTITY PRIMARY KEY, Note VARCHAR(20) NOT NULL);\nGO\nCREATE TABLE dbo.Plain (K VARCHAR(20) NOT NULL);\nGO\nCREATE TABLE dbo.Keyed (Id INT IDENTITY(100, 1) PRIMARY KEY, K VARCHAR(20) NOT NULL);\nGO\nCREATE TABLE dbo.Fronted (Id INT IDENTITY(200, 1) PRIMARY KEY, K VARCHAR(20) NOT NULL);\nGO\nCREATE TRIGGER dbo.FrontedInsert ON dbo.Fronted INSTEAD OF INSERT AS INSERT INTO dbo.Keyed (K) SELECT K FROM inserted;\nGO\n"
        + $"CREATE PROCEDURE dbo.P AS BEGIN\nINSERT INTO dbo.Audit (Note) VALUES ('a'); {expression} SELECT CASE WHEN SCOPE_IDENTITY() IS NULL THEN 'missing' ELSE 'set' END AS V;\nEND\nGO\n";
}
