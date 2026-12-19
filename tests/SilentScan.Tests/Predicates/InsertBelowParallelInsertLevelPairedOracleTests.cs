using SilentScan.Core.Predicates;
using SilentScan.Tests.Support;

namespace SilentScan.Tests.Predicates;

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.ForcedSerialInsertBelowParallelInsertLevelRuleId)]
public sealed class InsertBelowParallelInsertLevelPairedOracleTests : RuleOracle
{
    private const string Setup = """
        CREATE TABLE dbo.Big (Id INT NOT NULL, Grp INT NOT NULL, P CHAR(50) NOT NULL DEFAULT 'x');
        GO
        CREATE TABLE dbo.H (Id INT NOT NULL, Grp INT NOT NULL, P CHAR(50) NOT NULL);
        GO
        INSERT INTO dbo.Big (Id, Grp) SELECT TOP (100000) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)), ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) % 100 FROM sys.all_objects a CROSS JOIN sys.all_objects b;
        GO
        UPDATE STATISTICS dbo.Big WITH FULLSCAN;
        GO
        """;

    private const string Fired = "tablock-insert-select-into-a-heap";

    protected override int? MaximumCompatibilityLevel => 120;

    protected override IReadOnlyList<string> ScannerOnlyForms => [StatementForms.Procedure, StatementForms.DynamicSql];

    protected override IReadOnlyList<Func<IFinding, IFinding>> ClaimMutations { get; } =
    [
        finding => ((ForcedSerialFinding)finding) with { DetailText = "dbo.Missing" },
    ];

    protected override IReadOnlyList<OracleCase> FiringCases { get; } =
    [
        new(Fired, Setup, "INSERT INTO dbo.H WITH (TABLOCK) SELECT a.Id, a.Grp, a.P FROM dbo.Big AS a JOIN dbo.Big AS b ON a.Id = b.Id + 0;"),
        new("tablock-insert-into-a-heap-with-a-disabled-trigger", Setup + "\nCREATE TRIGGER dbo.TrH ON dbo.H AFTER INSERT AS BEGIN SET NOCOUNT ON; END;\nGO\nALTER TABLE dbo.H DISABLE TRIGGER TrH;\nGO\n", "INSERT INTO dbo.H WITH (TABLOCK) SELECT a.Id, a.Grp, a.P FROM dbo.Big AS a JOIN dbo.Big AS b ON a.Id = b.Id + 0;"),
    ];

    protected override IReadOnlyList<SilentCase> SilentCases { get; } =
    [
        new(new("insert-without-tablock", Setup, "INSERT INTO dbo.H SELECT a.Id, a.Grp, a.P FROM dbo.Big AS a JOIN dbo.Big AS b ON a.Id = b.Id + 0;"), Fired),
        new(new("tablock-insert-into-a-ledger-heap", Setup.Replace("P CHAR(50) NOT NULL);", "P CHAR(50) NOT NULL) WITH (LEDGER = ON (APPEND_ONLY = ON));", StringComparison.Ordinal), "INSERT INTO dbo.H WITH (TABLOCK) SELECT a.Id, a.Grp, a.P FROM dbo.Big AS a JOIN dbo.Big AS b ON a.Id = b.Id + 0;"), Fired, OwnSetup: true),
        new(new("tablock-insert-into-an-indexed-table", Setup + "\nCREATE INDEX IH ON dbo.H (Id);\nGO\n", "INSERT INTO dbo.H WITH (TABLOCK) SELECT a.Id, a.Grp, a.P FROM dbo.Big AS a JOIN dbo.Big AS b ON a.Id = b.Id + 0;"), Fired, OwnSetup: true),
        new(new("tablock-insert-into-a-heap-with-an-enabled-trigger", Setup + "\nCREATE TRIGGER dbo.TrH ON dbo.H AFTER INSERT AS BEGIN SET NOCOUNT ON; END;\nGO\n", "INSERT INTO dbo.H WITH (TABLOCK) SELECT a.Id, a.Grp, a.P FROM dbo.Big AS a JOIN dbo.Big AS b ON a.Id = b.Id + 0;"), Fired, OwnSetup: true),
    ];
}
