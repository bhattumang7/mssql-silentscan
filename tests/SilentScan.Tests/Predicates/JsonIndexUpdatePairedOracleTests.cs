using SilentScan.Core.Predicates;
using SilentScan.Tests.Support;

namespace SilentScan.Tests.Predicates;

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.ForcedSerialJsonIndexUpdateRuleId)]
public sealed class JsonIndexUpdatePairedOracleTests : RuleOracle
{
    private const string Setup = """
        CREATE TABLE dbo.Docs (Id INT NOT NULL PRIMARY KEY, Body JSON NOT NULL, Plain JSON NOT NULL, N INT NOT NULL);
        GO
        INSERT INTO dbo.Docs (Id, Body, Plain, N) SELECT TOP (2000) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)), '{"a":1}', '{"a":1}', 0 FROM sys.all_objects a CROSS JOIN sys.all_objects b;
        GO
        CREATE JSON INDEX IXJ ON dbo.Docs (Body) FOR ('$.a');
        GO
        """;

    private const string Fired = "update-of-a-json-indexed-column";

    protected override IReadOnlyList<string> ScannerOnlyForms => [StatementForms.Procedure, StatementForms.DynamicSql];

    protected override IReadOnlyList<Func<IFinding, IFinding>> ClaimMutations { get; } =
    [
        finding => ((ForcedSerialFinding)finding) with { DetailText = "dbo.Docs:Missing" },
    ];

    protected override IReadOnlyList<OracleCase> FiringCases { get; } =
    [
        new(Fired, Setup, "UPDATE dbo.Docs SET Body = '{\"a\":2}' WHERE Id > 0;"),
        new("modify-of-a-json-indexed-column", Setup, "UPDATE dbo.Docs SET Body.modify('$.a', 2) WHERE Id > 0;"),
        new("merge-update-of-a-json-indexed-column", Setup, "MERGE dbo.Docs AS d USING (SELECT Id FROM dbo.Docs) AS s ON d.Id = s.Id WHEN MATCHED THEN UPDATE SET d.Body = '{\"a\":2}';", Fired),
    ];

    protected override IReadOnlyList<SilentCase> SilentCases { get; } =
    [
        new(new("update-of-another-column", Setup, "UPDATE dbo.Docs SET N = N + 1 WHERE Id > 0;"), Fired),
        new(new("update-of-a-json-column-without-a-json-index", Setup, "UPDATE dbo.Docs SET Plain = '{\"a\":2}' WHERE Id > 0;"), Fired),
    ];
}
