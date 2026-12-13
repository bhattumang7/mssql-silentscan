using SilentScan.Core.Predicates;
using SilentScan.Tests.Support;

namespace SilentScan.Tests.Predicates;

[Trait("Category", "Oracle")]
public sealed class GlobalReadAfterResettingStatementEngineAgreementTests : OracleTestFixture
{
    private sealed record ReadCase(string Name, string Global, string Between, int EngineValue, bool Flagged);

    private const string RowCount = "@@ROWCOUNT";

    private const string Error = "@@ERROR";

    private static readonly ReadCase[] Cases =
    [
        new("RowCountDirectlyAfterUpdate", RowCount, "", 3, false),
        new("RowCountAfterSetNoCount", RowCount, "SET NOCOUNT ON;", 0, true),
        new("RowCountAfterSetOption", RowCount, "SET XACT_ABORT OFF;", 0, true),
        new("RowCountAfterPrint", RowCount, "PRINT 'x';", 0, true),
        new("RowCountAfterDeclareWithInitializer", RowCount, "DECLARE @W INT = 1;", 1, true),
        new("RowCountAfterSetVariable", RowCount, "DECLARE @V INT; SET @V = 5;", 1, true),
        new("RowCountAfterDeclareWithoutInitializer", RowCount, "DECLARE @W INT;", 3, false),
        new("RowCountAfterIf", RowCount, "IF 1 = 0 PRINT 'a';", 0, true),
        new("RowCountAfterIfWithInertBranches", RowCount, "IF OBJECT_ID('dbo.Missing') IS NULL BEGIN PRINT 'a'; END ELSE RETURN;", 0, true),
        new("RowCountAfterIfWithDmlInABranch", RowCount, "IF OBJECT_ID('dbo.Missing') IS NULL UPDATE dbo.R SET I = I;", 3, false),
        new("RowCountAfterExec", RowCount, "EXEC('SELECT 1 WHERE 1 = 0');", 0, false),
        new("RowCountAfterAnotherRead", RowCount, "DECLARE @S INT; SELECT @S = @@ROWCOUNT;", 1, true),
        new("RowCountAfterLabel", RowCount, "SET NOCOUNT ON; Lbl:", 0, false),
        new("RowCountAfterSevereRaiserror", RowCount, "BEGIN TRY RAISERROR('x', 16, 1); END TRY BEGIN CATCH END CATCH", 0, false),
        new("ErrorDirectlyAfterFailingInsert", Error, "", 515, false),
        new("ErrorAfterPrint", Error, "PRINT 'x';", 0, true),
        new("ErrorAfterIf", Error, "IF OBJECT_ID('dbo.Missing') IS NOT NULL PRINT 'a';", 0, true),
        new("ErrorAfterSetNoCount", Error, "SET NOCOUNT ON;", 0, true),
        new("ErrorAfterDeclareWithInitializer", Error, "DECLARE @W INT = 1;", 0, true),
        new("ErrorAfterDeclareWithoutInitializer", Error, "DECLARE @W INT;", 515, false),
    ];

    private static readonly Lazy<Task<HashSet<string>>> FlaggedProcedures = new(FlaggedProceduresAsync);

    public static TheoryData<string> CaseNames() => [.. Cases.Select(c => c.Name)];

    protected override string Ddl => FullDdl;

    private static string FullDdl => SchemaDdl + string.Concat(Cases.Select(ProcedureDdl));

    private static string SchemaDdl => """
        CREATE TABLE dbo.R (I INT NOT NULL);
        CREATE TABLE dbo.U (I INT NOT NULL);
        CREATE TABLE dbo.Observed (Name VARCHAR(100) NOT NULL, V INT NOT NULL);
        GO
        INSERT INTO dbo.R (I) VALUES (1), (2), (3);
        GO

        """;

    private static string ProcedureDdl(ReadCase c)
    {
        var producer = c.Global == RowCount
            ? "UPDATE dbo.R SET I = I;"
            : "DECLARE @N INT = NULL; INSERT INTO dbo.U (I) VALUES (@N);";

        return $"CREATE PROCEDURE dbo.P_{c.Name} AS BEGIN\n{producer}\n{c.Between}\nINSERT INTO dbo.Observed (Name, V) SELECT '{c.Name}', {c.Global};\nEND;\nGO\n";
    }

    private static async Task<HashSet<string>> FlaggedProceduresAsync()
    {
        var report = await EngineAuthoritativeScan.ScanAsync(FullDdl);
        return [.. report.FindingsByRuleId.Values.SelectMany(findings => findings).OfType<ControlFlowRiskFinding>()
            .Where(f => f.Kind == ControlFlowRiskFindingKind.GlobalReadAfterResettingStatement).Select(f => f.ModuleQualifiedName)];
    }

    [Theory]
    [MemberData(nameof(CaseNames))]
    public async Task ScannerReportsTheReadExactlyWhereTheEngineReturnsAnotherValueThanTheStatementBeforeTheResetLeft(string name)
    {
        var match = Cases.Single(c => c.Name == name);

        await SqlErrorNumberAsync($"EXEC dbo.P_{name};");
        var observed = await ScalarAsync<int>($"SELECT V FROM dbo.Observed WHERE Name = '{name}';");
        var flagged = (await FlaggedProcedures.Value).Contains($"dbo.P_{name}");

        Assert.Equal(match.EngineValue, observed);
        Assert.Equal(match.Flagged, flagged);
    }
}
