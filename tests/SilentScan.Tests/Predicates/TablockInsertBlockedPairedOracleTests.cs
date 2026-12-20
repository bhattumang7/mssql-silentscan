using SilentScan.Core.Predicates;
using SilentScan.Tests.Support;

namespace SilentScan.Tests.Predicates;

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.ForcedSerialTablockInsertBlockedRuleId)]
public sealed class TablockInsertBlockedPairedOracleTests : RuleOracle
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

    private const string Insert = "INSERT INTO dbo.H WITH (TABLOCK) SELECT a.Id, a.Grp, a.P FROM dbo.Big AS a JOIN dbo.Big AS b ON a.Id = b.Id + 0;";

    private const string Indexed = "tablock-insert-into-a-heap-with-a-nonclustered-index";

    private const string TempIndexed = "tablock-insert-into-a-temp-heap-with-a-nonclustered-index";

    private const string Triggered = "tablock-insert-into-a-heap-with-an-enabled-trigger";

    private const string SelfRead = "tablock-insert-that-reads-its-own-heap";

    protected override int? MinimumCompatibilityLevel => 130;

    protected override IReadOnlyList<string> ScannerOnlyForms => [StatementForms.Procedure, StatementForms.DynamicSql];

    protected override IReadOnlyList<Func<IFinding, IFinding>> ClaimMutations { get; } =
    [
        finding => ((ForcedSerialFinding)finding) with { DetailText = "dbo.Missing" },
    ];

    protected override IReadOnlyList<OracleCase> FiringCases { get; } =
    [
        new(Indexed, Setup + "\nCREATE INDEX IH ON dbo.H (Id);\nGO\n", Insert),
        new("tablockx-insert-into-an-indexed-heap", Setup + "\nCREATE INDEX IH ON dbo.H (Id);\nGO\n", Insert.Replace("(TABLOCK)", "(TABLOCKX)", StringComparison.Ordinal), Indexed),
        new("tablock-insert-into-a-heap-with-a-nonclustered-columnstore", Setup + "\nCREATE NONCLUSTERED COLUMNSTORE INDEX NH ON dbo.H (Id, Grp);\nGO\n", Insert, Indexed),
        new("tablock-insert-into-a-clustered-columnstore-with-a-rowstore-index", Setup + "\nCREATE CLUSTERED COLUMNSTORE INDEX CH ON dbo.H;\nCREATE INDEX IH ON dbo.H (Id);\nGO\n", Insert, Indexed),
        new(SelfRead, Setup + "\nINSERT INTO dbo.H SELECT Id, Grp, P FROM dbo.Big;\nGO\nUPDATE STATISTICS dbo.H WITH FULLSCAN;\nGO\n", "INSERT INTO dbo.H WITH (TABLOCK) SELECT a.Id, a.Grp, a.P FROM dbo.H AS a JOIN dbo.Big AS b ON a.Id = b.Id + 0;"),
        new("tablock-insert-that-reads-its-own-clustered-columnstore", Setup + "\nINSERT INTO dbo.H SELECT Id, Grp, P FROM dbo.Big;\nGO\nCREATE CLUSTERED COLUMNSTORE INDEX CH ON dbo.H;\nGO\n", "INSERT INTO dbo.H WITH (TABLOCK) SELECT a.Id, a.Grp, a.P FROM dbo.H AS a JOIN dbo.Big AS b ON a.Id = b.Id + 0;", SelfRead),
        new("tablock-insert-into-a-temp-heap-that-it-also-reads", Setup + "\nCREATE PROCEDURE dbo.P AS BEGIN CREATE TABLE #H (Id INT NOT NULL, Grp INT NOT NULL); INSERT INTO #H SELECT Id, Grp FROM dbo.Big; INSERT INTO #H WITH (TABLOCK) SELECT a.Id, a.Grp FROM #H AS a JOIN dbo.Big AS b ON a.Id = b.Id + 0 OPTION (USE HINT('ENABLE_PARALLEL_PLAN_PREFERENCE')); END\nGO\n", "EXEC dbo.P;", SelfRead),
        new("tablock-insert-into-a-ledger-heap", Setup.Replace("P CHAR(50) NOT NULL);", "P CHAR(50) NOT NULL) WITH (LEDGER = ON (APPEND_ONLY = ON));", StringComparison.Ordinal), Insert),
        new(TempIndexed, Setup + "\n" + TempModule(", INDEX IH (Id)", string.Empty), "EXEC dbo.P;"),
        new("tablock-insert-into-a-temp-heap-with-a-created-index", Setup + "\n" + TempModule(string.Empty, "CREATE INDEX IH ON #H (Id); "), "EXEC dbo.P;", TempIndexed),
        new(Triggered, Setup + "\nCREATE TRIGGER dbo.TrH ON dbo.H AFTER INSERT AS BEGIN SET NOCOUNT ON; END;\nGO\n", Insert),
    ];

    protected override IReadOnlyList<SilentCase> SilentCases { get; } =
    [
        new(new("tablock-insert-of-few-rows", Setup + "\nCREATE INDEX IH ON dbo.H (Id);\nGO\n", Insert.Replace("SELECT ", "SELECT TOP (10) ", StringComparison.Ordinal)), Indexed, OwnSetup: true),
        new(new("tablock-insert-into-a-bare-heap", Setup, Insert), Indexed, OwnSetup: true),
        new(new("tablock-insert-into-a-bare-clustered-columnstore", Setup + "\nCREATE CLUSTERED COLUMNSTORE INDEX CH ON dbo.H;\nGO\n", Insert), Indexed, OwnSetup: true),
        new(new("insert-without-tablock-into-an-indexed-heap", Setup + "\nCREATE INDEX IH ON dbo.H (Id);\nGO\n", "INSERT INTO dbo.H SELECT a.Id, a.Grp, a.P FROM dbo.Big AS a JOIN dbo.Big AS b ON a.Id = b.Id + 0;"), Indexed, OwnSetup: true),
        new(new("tablock-insert-into-a-bare-temp-heap", Setup + "\n" + TempModule(string.Empty, string.Empty), "EXEC dbo.P;"), TempIndexed, OwnSetup: true),
    ];

    private static string TempModule(string inline, string created) =>
        "CREATE PROCEDURE dbo.P AS BEGIN CREATE TABLE #H (Id INT NOT NULL, Grp INT NOT NULL" + inline + "); " + created
        + "INSERT INTO #H WITH (TABLOCK) SELECT a.Id, a.Grp FROM dbo.Big AS a JOIN dbo.Big AS b ON a.Id = b.Id + 0 OPTION (USE HINT('ENABLE_PARALLEL_PLAN_PREFERENCE')); END\nGO\n";
}
