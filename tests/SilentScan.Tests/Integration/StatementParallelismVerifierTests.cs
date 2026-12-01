using Microsoft.Data.SqlClient;
using SilentScan.Core.Predicates;
using SilentScan.Tests.Predicates;
using SilentScan.Verify.Oracle;

namespace SilentScan.Tests.Integration;

[Trait("Category", "Oracle")]
public sealed class StatementParallelismVerifierTests(ForcedSerialHintDockerDatabase database) : IClassFixture<ForcedSerialHintDockerDatabase>
{
    private const string OutputMarker = "OUTPUT deleted.Id";

    private const string DeleteSource = "FROM dbo.Work b JOIN (SELECT Grp, COUNT(*) AS c FROM dbo.BigTable GROUP BY Grp) g ON b.Grp = g.Grp WHERE g.c > 0";

    private const string ParallelSelect = "SELECT a.Grp, COUNT_BIG(*) AS Marker FROM dbo.BigTable a JOIN dbo.BigTable b ON a.Id = b.Id + 0 GROUP BY a.Grp";

    private static string DeleteWithOutput(string hint) => $"DELETE b {OutputMarker} {DeleteSource} {hint};";

    private static string DeleteWithoutOutput(string hint) => $"DELETE b {DeleteSource} {hint};";

    private static bool ClaimsTheOutputDelete(string text) => text.Contains(OutputMarker, StringComparison.Ordinal);

    private static string WithoutTheOutputClause(string text) => text.Replace(OutputMarker, string.Empty, StringComparison.Ordinal);

    private static bool ClaimsTheSelect(string text) => text.Contains("AS Marker", StringComparison.Ordinal);

    private static string WithTheSerialHint(string text) => text.Replace("MAXDOP 0", "MAXDOP 1", StringComparison.Ordinal);

    private sealed class Configured(Perturbation perturbation) : RuleVerifier<NotInNullableSubqueryFinding>
    {
        public override string RuleId => FindingRuleIds.NotInNullableSubqueryRuleId;

        protected override Perturbation Describe(NotInNullableSubqueryFinding finding) => perturbation;
    }

    private static PerturbationStep Alter(string procedure, string body) => async (connection, transaction, cancellationToken) =>
    {
        await using var command = new SqlCommand($"ALTER PROCEDURE {procedure} AS BEGIN {body} END;", connection, transaction);
        await command.ExecuteNonQueryAsync(cancellationToken);
        return -1;
    };

    private async Task<EngineVerification> JudgeAsync(string before, string after, Func<string, bool> claimed, Func<string, string> rewrite)
    {
        var procedure = $"dbo.VerifierProbe_{Guid.NewGuid():N}";
        await RunAsync($"CREATE PROCEDURE {procedure} AS BEGIN {before} END;");
        try
        {
            var perturbation = new Perturbation(
                [],
                Difference.ParallelismChanged,
                static (_, _, _) => Task.FromResult(0),
                Alter(procedure, after),
                static _ => false,
                options: new PerturbationOptions(PlanCompiledInModule: true, JudgedStatement: claimed, StatementRewrite: rewrite));
            var claim = new NotInNullableSubqueryFinding("Id", "dbo.T", "V", false, "claimed.sql", 1, 1);
            return await new Configured(perturbation).VerifyAsync(database.Server, database.Database, claim, $"EXEC {procedure};");
        }
        finally
        {
            await RunAsync($"DROP PROCEDURE {procedure};");
        }
    }

    private async Task RunAsync(string sql)
    {
        await using var connection = new SqlConnection(database.Server.BuildConnectionString(database.Database));
        await connection.OpenAsync();
        await using var command = new SqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync();
    }

    [Fact]
    public async Task ClaimedStatementSerialWithTheConstructAndParallelWithout_BeforeAnotherParallelStatement_IsConfirmed()
    {
        var result = await JudgeAsync(
            DeleteWithOutput("OPTION (MAXDOP 0)") + ParallelSelect + " OPTION (MAXDOP 0);",
            DeleteWithoutOutput("OPTION (MAXDOP 0)") + ParallelSelect + " OPTION (MAXDOP 0);",
            ClaimsTheOutputDelete,
            WithoutTheOutputClause);

        Assert.True(result.Verdict == EngineVerdict.Confirmed, $"{result.Verdict}: {result.Detail}");
    }

    [Fact]
    public async Task ClaimedStatementSerialWithTheConstructAndParallelWithout_AfterAnotherParallelStatement_IsConfirmed()
    {
        var result = await JudgeAsync(
            ParallelSelect + " OPTION (MAXDOP 0);" + DeleteWithOutput("OPTION (MAXDOP 0)"),
            ParallelSelect + " OPTION (MAXDOP 0);" + DeleteWithoutOutput("OPTION (MAXDOP 0)"),
            ClaimsTheOutputDelete,
            WithoutTheOutputClause);

        Assert.True(result.Verdict == EngineVerdict.Confirmed, $"{result.Verdict}: {result.Detail}");
    }

    [Fact]
    public async Task OnlyAnotherStatementGoingParallel_NeverConfirmsTheClaimedStatement()
    {
        var result = await JudgeAsync(
            DeleteWithOutput("OPTION (MAXDOP 1)") + ParallelSelect + " OPTION (MAXDOP 1);",
            DeleteWithoutOutput("OPTION (MAXDOP 1)") + ParallelSelect + " OPTION (MAXDOP 0);",
            ClaimsTheOutputDelete,
            WithoutTheOutputClause);

        Assert.True(result.Verdict != EngineVerdict.Confirmed, $"{result.Verdict}: {result.Detail}");
    }

    [Fact]
    public async Task ClaimedStatementSerialBothWays_IsRefuted()
    {
        var result = await JudgeAsync(
            DeleteWithOutput("OPTION (MAXDOP 1)"),
            DeleteWithoutOutput("OPTION (MAXDOP 1)"),
            ClaimsTheOutputDelete,
            WithoutTheOutputClause);

        Assert.True(result.Verdict == EngineVerdict.Refuted, $"{result.Verdict}: {result.Detail}");
    }

    [Fact]
    public async Task ClaimedStatementParallelWithTheConstructAndSerialWithout_IsNeverConfirmed()
    {
        var result = await JudgeAsync(
            ParallelSelect + " OPTION (MAXDOP 0);",
            ParallelSelect + " OPTION (MAXDOP 1);",
            ClaimsTheSelect,
            WithTheSerialHint);

        Assert.True(result.Verdict != EngineVerdict.Confirmed, $"{result.Verdict}: {result.Detail}");
    }

    [Fact]
    public async Task ClaimedStatementMissingFromTheModule_IsNotDecided()
    {
        var result = await JudgeAsync(
            DeleteWithOutput("OPTION (MAXDOP 0)") + ParallelSelect + " OPTION (MAXDOP 0);",
            DeleteWithoutOutput("OPTION (MAXDOP 0)") + ParallelSelect + " OPTION (MAXDOP 0);",
            static text => text.Contains("NoSuchStatement", StringComparison.Ordinal),
            WithoutTheOutputClause);

        Assert.True(result.Verdict == EngineVerdict.NotDecided, $"{result.Verdict}: {result.Detail}");
    }

    [Fact]
    public async Task ClaimedStatementWithNoCounterpartAfterTheRewrite_IsNotDecided()
    {
        var result = await JudgeAsync(
            DeleteWithOutput("OPTION (MAXDOP 0)") + ParallelSelect + " OPTION (MAXDOP 0);",
            DeleteWithoutOutput("OPTION (MAXDOP 0)") + ParallelSelect + " OPTION (MAXDOP 0);",
            ClaimsTheOutputDelete,
            static text => text.Replace(OutputMarker, "OUTPUT deleted.Grp", StringComparison.Ordinal));

        Assert.True(result.Verdict == EngineVerdict.NotDecided, $"{result.Verdict}: {result.Detail}");
    }

    [Fact]
    public async Task TwoStatementsClaimedBeforeTheRewrite_IsNotDecided()
    {
        var result = await JudgeAsync(
            DeleteWithOutput("OPTION (MAXDOP 0)") + DeleteWithOutput("OPTION (MAXDOP 0)").Replace("g.c > 0", "g.c > 1", StringComparison.Ordinal),
            DeleteWithoutOutput("OPTION (MAXDOP 0)") + DeleteWithoutOutput("OPTION (MAXDOP 0)").Replace("g.c > 0", "g.c > 1", StringComparison.Ordinal),
            ClaimsTheOutputDelete,
            WithoutTheOutputClause);

        Assert.True(result.Verdict == EngineVerdict.NotDecided, $"{result.Verdict}: {result.Detail}");
    }

    [Fact]
    public async Task TwoStatementsMatchingTheClaimedOneAfterTheRewrite_IsNotDecided()
    {
        var result = await JudgeAsync(
            DeleteWithOutput("OPTION (MAXDOP 0)") + DeleteWithoutOutput("OPTION (MAXDOP 0)"),
            DeleteWithoutOutput("OPTION (MAXDOP 0)") + DeleteWithoutOutput("OPTION (MAXDOP 0)"),
            static text => text.Contains(OutputMarker, StringComparison.Ordinal),
            WithoutTheOutputClause);

        Assert.True(result.Verdict == EngineVerdict.NotDecided, $"{result.Verdict}: {result.Detail}");
    }

    private const string GroupedSelect = "SELECT a.Grp, COUNT(*) AS Cnt FROM dbo.BigTable a JOIN dbo.BigTable b ON a.Id = b.Id + 0 GROUP BY a.Grp OPTION (MAXDOP 0);";

    private static bool ClaimsTheVariableInsert(string text) => text.Contains("INSERT INTO @t", StringComparison.Ordinal);

    private static string WithTheTemporaryTable(string text) => text.Replace("@t", "#t", StringComparison.Ordinal);

    [Fact]
    public async Task ClaimedInsertWithoutCounterpart_NeverBorrowsTheSelectItEndsWith()
    {
        var result = await JudgeAsync(
            $"DECLARE @t TABLE (Grp INT, Cnt INT); INSERT INTO @t (Grp, Cnt) {GroupedSelect} {GroupedSelect}",
            GroupedSelect,
            ClaimsTheVariableInsert,
            WithTheTemporaryTable);

        Assert.True(result.Verdict == EngineVerdict.NotDecided, $"{result.Verdict}: {result.Detail}");
    }

    [Fact]
    public async Task ClaimedStatementWithoutCounterpart_NeverBorrowsALongerStatementEndingWithItsText()
    {
        var result = await JudgeAsync(
            DeleteWithOutput("OPTION (MAXDOP 0)"),
            "WITH w AS (SELECT 1 AS k) " + DeleteWithoutOutput("OPTION (MAXDOP 0)"),
            ClaimsTheOutputDelete,
            WithoutTheOutputClause);

        Assert.True(result.Verdict == EngineVerdict.NotDecided, $"{result.Verdict}: {result.Detail}");
    }

    [Fact]
    public async Task StatementsTooLongForThePlanToQuoteInFull_AreNeverMatchedByTheirPrefix()
    {
        var padding = "/*" + new string('x', 4200) + "*/";
        var result = await JudgeAsync(
            $"DECLARE @t TABLE (Grp INT, Cnt INT); INSERT INTO @t (Grp, Cnt) {padding} {GroupedSelect}",
            $"CREATE TABLE #t (Grp INT, Cnt INT); INSERT INTO #t (Grp, Cnt) {padding} {GroupedSelect.Replace("GROUP BY a.Grp", "GROUP BY a.Grp HAVING COUNT(*) > 0", StringComparison.Ordinal)}",
            ClaimsTheVariableInsert,
            WithTheTemporaryTable);

        Assert.True(result.Verdict == EngineVerdict.NotDecided, $"{result.Verdict}: {result.Detail}");
    }

    [Fact]
    public async Task ClaimedStatementWithItsCounterpartAndALongerLookalike_IsJudgedOnTheCounterpart()
    {
        var result = await JudgeAsync(
            DeleteWithOutput("OPTION (MAXDOP 0)"),
            DeleteWithoutOutput("OPTION (MAXDOP 0)") + "WITH w AS (SELECT 1 AS k) " + DeleteWithoutOutput("OPTION (MAXDOP 0)"),
            ClaimsTheOutputDelete,
            WithoutTheOutputClause);

        Assert.True(result.Verdict == EngineVerdict.Confirmed, $"{result.Verdict}: {result.Detail}");
    }

    [Fact]
    public async Task ClaimedStatementNextToASimilarOneWithDifferentText_IsStillMatched()
    {
        var similar = DeleteWithoutOutput("OPTION (MAXDOP 0)").Replace("g.c > 0", "g.c > 1", StringComparison.Ordinal);
        var result = await JudgeAsync(
            DeleteWithOutput("OPTION (MAXDOP 0)") + similar,
            DeleteWithoutOutput("OPTION (MAXDOP 0)") + similar,
            ClaimsTheOutputDelete,
            WithoutTheOutputClause);

        Assert.True(result.Verdict == EngineVerdict.Confirmed, $"{result.Verdict}: {result.Detail}");
    }
}
