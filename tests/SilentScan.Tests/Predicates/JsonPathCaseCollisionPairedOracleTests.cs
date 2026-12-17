using SilentScan.Core.Predicates;
using SilentScan.Tests.Support;

namespace SilentScan.Tests.Predicates;

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.JsonPathCaseCollisionRuleId)]
public sealed class JsonPathCaseCollisionPairedOracleTests : RuleOracle
{
    private const string Collision = "paths-differing-only-in-letter-case";

    private const string JsonDocuments = """
        CREATE TABLE dbo.T (Id INT NOT NULL PRIMARY KEY, D JSON NOT NULL);
        GO
        INSERT INTO dbo.T (Id, D) VALUES (1, N'{"a":1,"A":2}');
        GO
        """;

    private const string SingleCaseJsonDocument = """
        CREATE TABLE dbo.T (Id INT NOT NULL PRIMARY KEY, D JSON NOT NULL);
        GO
        INSERT INTO dbo.T (Id, D) VALUES (1, N'{"a":1}');
        GO
        """;

    private const string TextDocuments = """
        CREATE TABLE dbo.T (Id INT NOT NULL PRIMARY KEY, D NVARCHAR(100) NOT NULL);
        GO
        INSERT INTO dbo.T (Id, D) VALUES (1, N'{"a":1,"A":2}');
        GO
        """;

    protected override int? MinimumCompatibilityLevel => 170;

    protected override IReadOnlyList<string> ScannerOnlyForms => [StatementForms.Procedure, StatementForms.View, StatementForms.DynamicSql];

    protected override IReadOnlyList<Func<IFinding, IFinding>> ClaimMutations { get; } =
    [
        finding => ((JsonPathCaseCollisionFinding)finding) with { CallTextWithDistinctPath = ((JsonPathCaseCollisionFinding)finding).CallText },
        finding => ((JsonPathCaseCollisionFinding)finding) with { CallText = "JSON_VALUE(D, '$.Z')" },
    ];

    protected override IReadOnlyList<OracleCase> FiringCases { get; } =
    [
        new(Collision, JsonDocuments, "SELECT JSON_VALUE(D, '$.a') AS X, JSON_VALUE(D, '$.A') AS Y FROM dbo.T;"),
        new("path-exists-after-value", SingleCaseJsonDocument, "SELECT JSON_VALUE(D, '$.a') AS X, JSON_PATH_EXISTS(D, '$.A') AS Y FROM dbo.T;", Collision),
    ];

    protected override IReadOnlyList<SilentCase> SilentCases { get; } =
    [
        new(new("nvarchar-document", TextDocuments, "SELECT JSON_VALUE(D, '$.a') AS X, JSON_VALUE(D, '$.A') AS Y FROM dbo.T;"), Collision, OwnSetup: true),
    ];
}
