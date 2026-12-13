using SilentScan.Core.Predicates;
using SilentScan.Tests.Support;

namespace SilentScan.Tests.Predicates;

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.ControlFlowRiskGlobalReadAfterResettingStatementRuleId)]
public sealed class GlobalReadAfterResettingStatementPairedOracleTests : RuleOracle
{
    private const string AfterPrint = "row-count-read-after-print";

    private const string Statement = "EXEC dbo.P;";

    protected override IReadOnlyList<Func<IFinding, IFinding>> ClaimMutations { get; } =
    [
        finding => ((ControlFlowRiskFinding)finding) with { SourcePath = "dbo.Other" },
        finding => ((ControlFlowRiskFinding)finding) with { RewritableFragmentText ="PRINT 'never written';" },
    ];

    protected override IReadOnlyList<OracleCase> FiringCases { get; } =
    [
        new(AfterPrint, Module("PRINT 'x';"), Statement),
        new("row-count-read-inside-an-if-branch", Module("IF 1 = 1 SELECT @@ROWCOUNT AS V;"), Statement),
        new("row-count-read-in-an-else-if", Module("IF @@ERROR <> 0 SELECT -1 AS V; ELSE IF @@ROWCOUNT = 0 SELECT 0 AS V; ELSE SELECT 1 AS V;"), Statement),
        new("row-count-read-after-if", Module("IF 1 = 0 PRINT 'a';"), Statement),
        new("row-count-read-after-set-option", Module("SET NOCOUNT ON;"), Statement),
        new("row-count-read-after-declare-with-initializer", Module("DECLARE @W INT = 1;"), Statement),
        new("row-count-read-after-set-variable", Module("DECLARE @V INT; SET @V = 5;"), Statement),
        new("row-count-read-after-waitfor", Module("WAITFOR DELAY '00:00:00';"), Statement),
        new("row-count-read-after-informational-raiserror", Module("RAISERROR('x', 10, 1);"), Statement),
        new("row-count-read-after-transaction-pair", Module("BEGIN TRANSACTION; COMMIT TRANSACTION;"), Statement),
        new("row-count-read-after-two-resetting-statements", Module("SET NOCOUNT ON; PRINT 'x';"), Statement),
        new("row-count-read-after-print-also-written-earlier", Module("PRINT 'x';", "PRINT 'x';"), Statement),
    ];

    protected override IReadOnlyList<SilentCase> SilentCases { get; } =
    [
        new(new("row-count-read-directly-after-the-update", Module(string.Empty), Statement), AfterPrint, OwnSetup: true),
        new(new("row-count-read-after-declare-without-initializer", Module("DECLARE @W INT;"), Statement), AfterPrint, OwnSetup: true),
        new(new("row-count-read-after-if-with-dml-in-a-branch", Module("IF 1 = 1 UPDATE dbo.R SET I = I;", "SET NOCOUNT ON;"), Statement), AfterPrint,
            finding => ((ControlFlowRiskFinding)finding) with
            {
                RewritableFragmentText = "IF 1 = 1 UPDATE dbo.R SET I = I;",
                FragmentOffsetInModule = ((ControlFlowRiskFinding)finding).FragmentOffsetInModule + "SET NOCOUNT ON;".Length,
            },
            OwnSetup: true),
        new(new("row-count-read-after-dml-inside-the-branch", Module("IF 1 = 1 BEGIN UPDATE dbo.R SET I = I; SELECT @@ROWCOUNT AS V; END", "SET NOCOUNT ON;"), Statement), AfterPrint,
            finding => ((ControlFlowRiskFinding)finding) with
            {
                RewritableFragmentText = "IF 1 = 1 BEGIN UPDATE dbo.R SET I = I; SELECT @@ROWCOUNT AS V; END",
                ReplacementFragmentText = "SELECT @@ROWCOUNT AS V;",
                FragmentOffsetInModule = ((ControlFlowRiskFinding)finding).FragmentOffsetInModule + "SET NOCOUNT ON;".Length,
            },
            OwnSetup: true),
        new(new("row-count-read-after-exec", Module("EXEC('SELECT 1 WHERE 1 = 0');"), Statement), AfterPrint, OwnSetup: true),
    ];

    private static string Module(string between, string before = "") =>
        "CREATE TABLE dbo.R (I INT NOT NULL);\nGO\nINSERT INTO dbo.R (I) VALUES (1), (2), (3);\nGO\n"
        + $"CREATE PROCEDURE dbo.P AS BEGIN\n{before}\nUPDATE dbo.R SET I = I;\n{between}\nSELECT @@ROWCOUNT AS V;\nEND\nGO\n";
}
