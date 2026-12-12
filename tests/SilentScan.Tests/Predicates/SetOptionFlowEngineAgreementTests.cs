using System.Diagnostics;
using Microsoft.Data.SqlClient;
using Microsoft.SqlServer.TransactSql.ScriptDom;
using SilentScan.Core.Catalog;
using SilentScan.Core.Parsing;
using SilentScan.Core.Predicates;
using SilentScan.Core.TypeInference;

namespace SilentScan.Tests.Predicates;

public sealed class SetOptionFlowFixture : ScannedDatabaseFixture
{
    internal const string Ddl = """
        CREATE TABLE dbo.T (id INT NOT NULL, a VARCHAR(10) NULL, b VARCHAR(10) NOT NULL);
        INSERT INTO dbo.T (id, a, b) VALUES (1, NULL, 'b');
        CREATE TABLE dbo.P (id INT NOT NULL PRIMARY KEY);
        CREATE TABLE dbo.C (id INT NOT NULL PRIMARY KEY, pid INT NOT NULL, name VARCHAR(10) NOT NULL);
        INSERT INTO dbo.P (id) VALUES (1), (2);
        INSERT INTO dbo.C (id, pid, name) VALUES (1, 1, 'x');
        CREATE TABLE dbo.Log (i INT IDENTITY NOT NULL PRIMARY KEY, v VARCHAR(40) NULL);
        CREATE TABLE dbo.Source (v VARCHAR(20) NOT NULL);
        INSERT INTO dbo.Source (v) VALUES ('abcdefghij');
        CREATE TABLE dbo.Target (v VARCHAR(5) NOT NULL);
        CREATE TABLE dbo.Filtered (a INT NOT NULL);
        CREATE INDEX IX_Filtered ON dbo.Filtered (a) WHERE a > 0;
        GO
        CREATE TYPE dbo.ShortValues AS TABLE (v VARCHAR(5) NOT NULL);
        GO
        CREATE PROCEDURE dbo.Producer AS SELECT v FROM dbo.Source;
        GO
        CREATE PROCEDURE dbo.ShortValuesCallee @t dbo.ShortValues READONLY AS SELECT v FROM @t;
        GO
        CREATE PROCEDURE dbo.DecimalCallee @p DECIMAL(10, 2) AS INSERT INTO dbo.Log (v) VALUES (CONVERT(VARCHAR(30), @p));
        GO
        CREATE PROCEDURE dbo.Defaults_Off AS BEGIN SET ANSI_DEFAULTS OFF; INSERT INTO dbo.Filtered (a) VALUES (1); SELECT a FROM dbo.Filtered WHERE a > 0; END
        GO
        CREATE PROCEDURE dbo.Defaults_OffThenWarningsOn AS BEGIN SET ANSI_DEFAULTS OFF; SET ANSI_WARNINGS ON; INSERT INTO dbo.Filtered (a) VALUES (1); SELECT a FROM dbo.Filtered WHERE a > 0; END
        GO
        CREATE PROCEDURE dbo.Defaults_OffThenDefaultsOn AS BEGIN SET ANSI_DEFAULTS OFF; SET ANSI_DEFAULTS ON; SET IMPLICIT_TRANSACTIONS OFF; INSERT INTO dbo.Filtered (a) VALUES (1); SELECT a FROM dbo.Filtered WHERE a > 0; END
        GO

        """;

    protected override string Script => Ddl + string.Concat(SetOptionFlowEngineAgreementTests.Cases.Select(c =>
        $"CREATE PROCEDURE dbo.{c.Procedure} AS BEGIN {c.Body} END\nGO\n"));
}

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.WriteLossNumericScaleNarrowingRuleId)]
public sealed class SetOptionFlowEngineAgreementTests(SetOptionFlowFixture fixture) : IClassFixture<SetOptionFlowFixture>
{
    internal enum Consumer
    {
        Concat,
        OuterJoin,
        ProcArgument,
        ExecuteSql,
        TempTableExec,
        TableValuedArgument,
        WriteLoss,
    }

    internal sealed record FlowCase(string Name, Consumer Consumer, string Body, string Logged, bool Reported)
    {
        public string Procedure => "Flow_" + Name;
    }

    private const string Concat = "INSERT INTO dbo.Log (v) SELECT a + b FROM dbo.T;";

    private const string Join = "INSERT INTO dbo.Log (v) SELECT CONVERT(VARCHAR(10), COUNT(*)) FROM dbo.P AS p LEFT JOIN dbo.C AS c ON c.pid = p.id WHERE c.name + 'x' = 'x';";

    private const string ProcArgument = "EXEC dbo.DecimalCallee @v;";

    private const string ExecuteSql = "EXEC sp_executesql N'INSERT INTO dbo.Log (v) VALUES (CONVERT(VARCHAR(30), @p));', N'@p DECIMAL(10, 2)', @p = @v;";

    private const string TempTableExec = "INSERT INTO #t EXEC dbo.Producer; INSERT INTO dbo.Log (v) SELECT v FROM #t; DELETE FROM #t;";

    private const string TableValuedArgument = "INSERT INTO @t SELECT v FROM dbo.Source; INSERT INTO dbo.Log (v) SELECT v FROM @t; DELETE FROM @t; EXEC dbo.ShortValuesCallee @t;";

    private const string WriteLoss = "INSERT INTO dbo.Target (v) SELECT v FROM dbo.Source; INSERT INTO dbo.Log (v) SELECT v FROM dbo.Target; DELETE FROM dbo.Target;";

    private const string ConcatOff = "SET CONCAT_NULL_YIELDS_NULL OFF;";

    private const string RoundAbortOn = "SET NUMERIC_ROUNDABORT ON;";

    private const string Fail = "SET @x = 1 / 0;";

    private const string Locals = "DECLARE @i INT = 0, @j INT = 0, @k INT = 0, @x INT; ";

    private static string Loop(string statement, string after) =>
        $"{Locals}WHILE @i < 2 BEGIN {statement} {after} SET @i += 1; END";

    private static string Caught(string option, string statement) =>
        $"{Locals}BEGIN TRY {option} {Fail} END TRY BEGIN CATCH {statement} END CATCH";

    private static string LoopWarnings(string declarations, string statement) =>
        $"{declarations}{Locals}SET ANSI_WARNINGS OFF; WHILE @i < 2 BEGIN {statement} SET ANSI_WARNINGS ON; SET @i += 1; END";

    private static string CaughtWarnings(string declarations, string statement) =>
        $"{declarations}{Locals}SET ANSI_WARNINGS OFF; BEGIN TRY SET ANSI_WARNINGS ON; {Fail} SET ANSI_WARNINGS OFF; END TRY BEGIN CATCH {statement} END CATCH";

    private static string StraightWarnings(string declarations, string statement) =>
        $"{declarations}{Locals}SET ANSI_WARNINGS OFF; {statement}";

    private const string DecimalLocal = "DECLARE @v DECIMAL(10, 4) = 1.2345; ";

    private const string TempLocal = "CREATE TABLE #t (v VARCHAR(5) NOT NULL); ";

    private const string TableLocal = "DECLARE @t dbo.ShortValues; ";

    internal static readonly FlowCase[] Cases =
    [
        new("ConcatStraight", Consumer.Concat, $"{Concat} {ConcatOff}", "NULL", true),
        new("ConcatSetThenReset", Consumer.Concat, $"{ConcatOff} SET CONCAT_NULL_YIELDS_NULL ON; {Concat}", "NULL", true),
        new("ConcatLoop", Consumer.Concat, Loop(Concat, ConcatOff), "NULL,b", false),
        new("ConcatCatch", Consumer.Concat, Caught(ConcatOff, Concat), "b", false),
        new("ConcatNestedTryRethrow", Consumer.Concat,
            $"{Locals}BEGIN TRY BEGIN TRY {ConcatOff} {Fail} END TRY BEGIN CATCH THROW; END CATCH END TRY BEGIN CATCH {Concat} END CATCH", "b", false),
        new("ConcatInnerCatchRaisesAgain", Consumer.Concat,
            $"{Locals}BEGIN TRY BEGIN TRY {ConcatOff} {Fail} END TRY BEGIN CATCH RAISERROR('again', 16, 1); END CATCH END TRY BEGIN CATCH {Concat} END CATCH", "b", false),
        new("ConcatErrorInNestedBlockAfterSet", Consumer.Concat,
            $"{Locals}BEGIN TRY IF @i = 0 BEGIN BEGIN {ConcatOff} {Fail} END END SET CONCAT_NULL_YIELDS_NULL ON; END TRY BEGIN CATCH {Concat} END CATCH", "b", false),
        new("ConcatReturnInTry", Consumer.Concat,
            $"BEGIN TRY {ConcatOff} RETURN; END TRY BEGIN CATCH {Concat} END CATCH {Concat}", "", false),
        new("ConcatSetAsTheLastTryStatementAfterTheError", Consumer.Concat,
            $"{Locals}BEGIN TRY {Fail} {ConcatOff} END TRY BEGIN CATCH {Concat} END CATCH", "NULL", true),
        new("ConcatSetInTheLastStatementOfALoopWhoseConditionRaises", Consumer.Concat,
            $"{Locals}BEGIN TRY WHILE 1 / (1 - @i) > 0 BEGIN SET @i = 1; {ConcatOff} END END TRY BEGIN CATCH {Concat} END CATCH", "b", false),
        new("ConcatSetInTheLastBranchOfTheTryAfterTheError", Consumer.Concat,
            $"{Locals}BEGIN TRY {Fail} IF @i = 0 BEGIN {ConcatOff} END END TRY BEGIN CATCH {Concat} END CATCH", "NULL", true),
        new("WriteLossSetAsTheLastTryStatementAfterTheError", Consumer.WriteLoss,
            $"{Locals}SET ANSI_WARNINGS OFF; BEGIN TRY SET @x = CAST('x' AS INT); SET ANSI_WARNINGS ON; END TRY BEGIN CATCH {WriteLoss} END CATCH", "abcde", true),
        new("ConcatCatchAroundAnInnerLoopThatIsReadAgain", Consumer.Concat,
            $"{Locals}WHILE @i < 2 BEGIN SET @i += 1; SET CONCAT_NULL_YIELDS_NULL ON; BEGIN TRY SET @j = 0; WHILE @j < 1 BEGIN SET @j += 1; {ConcatOff} SET @x = 1 / (2 - @i); SET CONCAT_NULL_YIELDS_NULL ON; END END TRY BEGIN CATCH PRINT 'c'; END CATCH END {Concat}", "b", false),
        new("ConcatThrowInTry", Consumer.Concat,
            $"BEGIN TRY {ConcatOff} THROW 50000, 'x', 1; END TRY BEGIN CATCH {Concat} END CATCH", "b", false),
        new("ConcatGotoOutOfTry", Consumer.Concat,
            $"BEGIN TRY {ConcatOff} GOTO done; END TRY BEGIN CATCH PRINT 'c'; END CATCH done: {Concat}", "b", false),
        new("ConcatAfterGotoInTheSameList", Consumer.Concat, $"{ConcatOff} GOTO done; done: {Concat}", "b", false),
        new("ConcatAfterSetThenBreak", Consumer.Concat,
            $"WHILE 1 = 1 BEGIN {ConcatOff} BREAK; SET CONCAT_NULL_YIELDS_NULL ON; END {Concat}", "b", false),
        new("ConcatAfterSetThenContinue", Consumer.Concat,
            $"{Locals}WHILE @i < 2 BEGIN IF @i = 1 BEGIN {Concat} BREAK; END SET @i += 1; {ConcatOff} CONTINUE; SET CONCAT_NULL_YIELDS_NULL ON; END", "b", false),
        new("ConcatBreakBeforeSet", Consumer.Concat,
            $"{Locals}WHILE @i < 2 BEGIN SET @i += 1; BREAK; {ConcatOff} END {Concat}", "NULL", true),
        new("ConcatGotoSkipsTheSet", Consumer.Concat, $"GOTO skip; {ConcatOff} skip: {Concat}", "NULL", true),
        new("ConcatGotoBackwardCarriesTheSet", Consumer.Concat,
            $"{Locals}again: {Concat} SET @i += 1; {ConcatOff} IF @i < 2 GOTO again;", "NULL,b", false),
        new("ConcatGotoOutOfALoop", Consumer.Concat,
            $"WHILE 1 = 1 BEGIN {ConcatOff} GOTO done; SET CONCAT_NULL_YIELDS_NULL ON; END done: {Concat}", "b", false),
        new("ConcatContinueCarriesTheSetToTheNextIteration", Consumer.Concat,
            $"{Locals}WHILE @i < 2 BEGIN {Concat} SET @i += 1; IF @i = 1 BEGIN {ConcatOff} CONTINUE; END SET CONCAT_NULL_YIELDS_NULL ON; END", "NULL,b", false),
        new("ConcatSetInABranchThatReturns", Consumer.Concat,
            $"{Locals}IF @i = 1 BEGIN {ConcatOff} RETURN; END {Concat}", "NULL", true),
        new("WriteLossAfterGoto", Consumer.WriteLoss, $"SET ANSI_WARNINGS OFF; GOTO done; done: {WriteLoss}", "abcde", true),
        new("WriteLossUnderAnsiDefaultsOff", Consumer.WriteLoss, $"SET ANSI_DEFAULTS OFF; {WriteLoss}", "abcde", true),
        new("TempTableExecUnderAnsiDefaultsOff", Consumer.TempTableExec, $"{TempLocal}SET ANSI_DEFAULTS OFF; {TempTableExec}", "abcde", true),
        new("TableValuedArgumentUnderAnsiDefaultsOff", Consumer.TableValuedArgument, $"{TableLocal}SET ANSI_DEFAULTS OFF; {TableValuedArgument}", "abcde", true),
        new("ConcatNestedLoops", Consumer.Concat,
            $"{Locals}WHILE @i < 2 BEGIN SET @j = 0; WHILE @j < 2 BEGIN {Concat} SET @j += 1; END {ConcatOff} SET @i += 1; END", "NULL,NULL,b,b", false),
        new("ConcatThreeNestedLoops", Consumer.Concat,
            $"{Locals}WHILE @i < 2 BEGIN SET @j = 0; WHILE @j < 1 BEGIN SET @k = 0; WHILE @k < 1 BEGIN {Concat} SET @k += 1; END SET @j += 1; END {ConcatOff} SET @i += 1; END", "NULL,b", false),
        new("ConcatLoopInsideCatch", Consumer.Concat,
            $"{Locals}BEGIN TRY {Fail} END TRY BEGIN CATCH WHILE @i < 2 BEGIN {Concat} {ConcatOff} SET @i += 1; END END CATCH", "NULL,b", false),
        new("JoinStraight", Consumer.OuterJoin, $"{Join} {ConcatOff}", "0", true),
        new("JoinLoop", Consumer.OuterJoin, Loop(Join, ConcatOff), "0,1", false),
        new("JoinCatch", Consumer.OuterJoin, Caught(ConcatOff, Join), "1", false),
        new("ProcArgumentStraight", Consumer.ProcArgument, $"{DecimalLocal}{ProcArgument} {RoundAbortOn}", "1.23", true),
        new("ProcArgumentLoop", Consumer.ProcArgument, DecimalLocal + Loop(ProcArgument, RoundAbortOn), "1.23,err8114", false),
        new("ProcArgumentCatch", Consumer.ProcArgument, DecimalLocal + Caught(RoundAbortOn, ProcArgument), "err8114", false),
        new("ExecuteSqlStraight", Consumer.ExecuteSql, $"{DecimalLocal}{ExecuteSql} {RoundAbortOn}", "1.23", true),
        new("ExecuteSqlLoop", Consumer.ExecuteSql, DecimalLocal + Loop(ExecuteSql, RoundAbortOn), "1.23,err8114", false),
        new("ExecuteSqlCatch", Consumer.ExecuteSql, DecimalLocal + Caught(RoundAbortOn, ExecuteSql), "err8114", false),
        new("TempTableExecStraight", Consumer.TempTableExec, StraightWarnings(TempLocal, TempTableExec), "abcde", true),
        new("TempTableExecLoop", Consumer.TempTableExec, LoopWarnings(TempLocal, TempTableExec), "abcde,err8152", false),
        new("TempTableExecCatch", Consumer.TempTableExec, CaughtWarnings(TempLocal, TempTableExec), "err8152", false),
        new("TableValuedArgumentStraight", Consumer.TableValuedArgument, StraightWarnings(TableLocal, TableValuedArgument), "abcde", true),
        new("TableValuedArgumentLoop", Consumer.TableValuedArgument, LoopWarnings(TableLocal, TableValuedArgument), "abcde,err2628", false),
        new("TableValuedArgumentCatch", Consumer.TableValuedArgument, CaughtWarnings(TableLocal, TableValuedArgument), "err2628", false),
        new("WriteLossStraight", Consumer.WriteLoss, StraightWarnings(string.Empty, WriteLoss), "abcde", true),
        new("WriteLossLoop", Consumer.WriteLoss, LoopWarnings(string.Empty, WriteLoss), "abcde,err2628", false),
        new("WriteLossCatch", Consumer.WriteLoss, CaughtWarnings(string.Empty, WriteLoss), "err2628", false),
    ];

    public static TheoryData<string> CaseNames()
    {
        var data = new TheoryData<string>();
        foreach (var flowCase in Cases)
        {
            data.Add(flowCase.Name);
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(CaseNames))]
    public async Task TheScannerAndTheEngineAgreeAboutTheSettingThatReachesTheStatementOnBothServers(string name)
    {
        var flowCase = Cases.Single(c => c.Name == name);
        Assert.NotEmpty(fixture.Servers);

        foreach (var server in fixture.Servers)
        {
            await using var connection = server.Connect();
            await connection.OpenAsync();
            await using var command = new SqlCommand(
                $"DELETE FROM dbo.Log; DELETE FROM dbo.Target; BEGIN TRY EXEC dbo.{flowCase.Procedure}; END TRY BEGIN CATCH INSERT INTO dbo.Log (v) VALUES ('err' + CONVERT(VARCHAR(10), ERROR_NUMBER())); END CATCH; "
                + "SELECT ISNULL(STRING_AGG(ISNULL(v, 'NULL'), ',') WITHIN GROUP (ORDER BY i), '') FROM dbo.Log;",
                connection);
            await using var reader = await command.ExecuteReaderAsync();
            var logged = string.Empty;
            do
            {
                while (await reader.ReadAsync())
                {
                    if (reader.FieldCount == 1 && reader.GetFieldType(0) == typeof(string))
                    {
                        logged = reader.GetString(0);
                    }
                }
            }
            while (await reader.NextResultAsync());

            Assert.True(flowCase.Logged == logged, $"{name} on {server.Label}: the engine logged '{logged}', expected '{flowCase.Logged}'.");

            var findings = Findings(server, flowCase.Consumer).Count(path => ScannedDatabaseFixture.NamesProcedure(path, flowCase.Procedure));
            Assert.True(flowCase.Reported == findings > 0, $"{name} on {server.Label}: the scanner reported {findings} finding(s), expected reported={flowCase.Reported}.");
        }
    }

    private static IEnumerable<string> Findings(ScannedServer server, Consumer consumer)
    {
        var all = server.Report.FindingsByRuleId.Values.SelectMany(f => f);
        return consumer switch
        {
            Consumer.Concat => all.OfType<StringConcatNullFinding>().Select(f => f.SourcePath),
            Consumer.OuterJoin => all.OfType<OuterJoinPredicateCollapseFinding>().Select(f => f.SourcePath),
            Consumer.ProcArgument => all.OfType<ProcCallArgumentMismatchFinding>().Select(f => f.SourcePath),
            Consumer.ExecuteSql => all.OfType<SpExecuteSqlParameterMismatchFinding>().Select(f => f.SourcePath),
            Consumer.TempTableExec => all.OfType<TempTableExecShapeFinding>().Select(f => f.SourcePath),
            Consumer.TableValuedArgument => all.OfType<ProcCallTableValuedArgumentMismatchFinding>().Select(f => f.SourcePath),
            _ => all.OfType<WriteLossFinding>().Select(f => f.SourcePath),
        };
    }

    private const int DeepNesting = 24;

    private const int DeeperNesting = 32;

    private static readonly TimeSpan DeepNestingBudget = TimeSpan.FromSeconds(3);

    [Fact]
    public async Task DeeplyNestedLoopsThatFlipTheSettingAreReadQuicklyAndAgreeWithBothServers()
    {
        var levels = Enumerable.Range(0, DeepNesting).ToList();
        string[] lines =
        [
            "DECLARE " + string.Join(", ", levels.Select(l => $"@n{l} INT = 0")) + ";",
            .. levels.Select(l => $"WHILE @n{l} < 1 BEGIN SET @n{l} = 1; SET CONCAT_NULL_YIELDS_NULL ON;"),
            "SELECT a + b FROM dbo.T;",
            .. levels.Select(_ => "SET CONCAT_NULL_YIELDS_NULL OFF; END"),
            "SELECT a + b FROM dbo.T;",
        ];
        var script = string.Join('\n', lines);

        Assert.NotEmpty(fixture.Servers);
        var parsed = SqlScriptParser.ParseText("deep.sql", script);
        var ddl = SqlScriptParser.ParseText("ddl.sql", SetOptionFlowFixture.Ddl);
        Assert.False(parsed.HasErrors || ddl.HasErrors);
        var catalog = CatalogBuilder.Build([ddl, parsed]);

        var watch = Stopwatch.StartNew();
        var reported = StringConcatNullScanner.Scan(parsed, catalog).Select(f => f.Line).Distinct().Order().ToList();
        watch.Stop();

        Assert.Equal([DeepNesting + 2], reported);
        Assert.True(watch.Elapsed < DeepNestingBudget, $"The scan took {watch.Elapsed}.");

        foreach (var server in fixture.Servers)
        {
            await using var connection = server.Connect();
            await connection.OpenAsync();
            await using var command = new SqlCommand(script, connection);
            var observed = new List<string>();
            await using var reader = await command.ExecuteReaderAsync();
            do
            {
                while (await reader.ReadAsync())
                {
                    observed.Add(await reader.IsDBNullAsync(0) ? "NULL" : reader.GetString(0));
                }
            }
            while (await reader.NextResultAsync());

            Assert.Equal(["NULL", "b"], observed);
        }
    }

    [Theory]
    [InlineData("Defaults_Off", new[] { SetOptionFindingKind.AnsiWarningsOffBlocksIndexedFeature, SetOptionFindingKind.AnsiPaddingOffBlocksIndexedFeature })]
    [InlineData("Defaults_OffThenWarningsOn", new[] { SetOptionFindingKind.AnsiPaddingOffBlocksIndexedFeature })]
    [InlineData("Defaults_OffThenDefaultsOn", new SetOptionFindingKind[0])]
    public async Task TurningTheAnsiDefaultsOffIsReportedForTheSettingsThatStillBlockTheIndexedFeatureOnBothServers(
        string procedure, SetOptionFindingKind[] expected)
    {
        Assert.NotEmpty(fixture.Servers);

        foreach (var server in fixture.Servers)
        {
            var reported = server.Report.FindingsByRuleId.Values.SelectMany(f => f).OfType<SetOptionFinding>()
                .Where(f => ScannedDatabaseFixture.NamesProcedure(f.SourcePath, procedure))
                .Select(f => f.Kind)
                .Order()
                .ToList();
            Assert.Equal(expected.Order(), reported);

            await using var connection = server.Connect();
            await connection.OpenAsync();
            await using var command = new SqlCommand($"EXEC dbo.{procedure};", connection);
            var failure = await Record.ExceptionAsync(() => command.ExecuteNonQueryAsync());
            Assert.True(expected.Length > 0 == failure is SqlException { Number: 1934 }, $"{procedure} on {server.Label}: {failure?.Message ?? "no error"}");
        }
    }

    [Fact]
    public async Task AVariableThatDeeplyNestedLoopsAssignIsFollowedQuicklyAndAgreesWithBothServers()
    {
        var levels = Enumerable.Range(0, DeeperNesting).ToList();
        string[] lines =
        [
            "DECLARE @x VARCHAR(10), "+ string.Join(", ", levels.Select(l => $"@n{l} INT = 0")) + ";",
            .. levels.Select(l => $"WHILE @n{l} < 1 BEGIN SET @n{l} = 1;"),
            "SET @x = 'a';",
            .. levels.Select(_ => "END"),
            "SELECT @x;",
        ];
        var script = string.Join('\n', lines);

        Assert.NotEmpty(fixture.Servers);
        var parsed = SqlScriptParser.ParseText("deep.sql", script);
        Assert.False(parsed.HasErrors);
        var statements = ((TSqlScript)parsed.Fragment).Batches[0].Statements;

        var (flow, literal) = await Task.Run(() => (
                ScopeVariableFlowTracker.WasAssignedBeforeCall(statements, "@x", statements[^1]),
                ScopeVariableFlowTracker.ResolvePropagatedLiteral("@x", statements, "deep.sql", statements[^1])))
            .WaitAsync(DeepNestingBudget);

        Assert.True(flow.Assigned);
        Assert.False(flow.Approximate);
        Assert.Null(literal);

        foreach (var server in fixture.Servers)
        {
            await using var connection = server.Connect();
            await connection.OpenAsync();
            await using var command = new SqlCommand(script, connection);
            Assert.Equal("a", await command.ExecuteScalarAsync());
        }
    }

    internal enum ScriptConsumer
    {
        OuterJoin,
        SetOption,
        EqualsNull,
        NotInNullableSubquery,
    }

    internal sealed record ScriptCase(string Name, ScriptConsumer Consumer, string Script, int Observed, bool Reported);

    private const string CountEqualsNull = "SELECT COUNT(*) FROM dbo.T WHERE a = NULL;";

    private const string CountNotIn = "SELECT COUNT(*) FROM dbo.C WHERE name NOT IN (SELECT a FROM dbo.T);";

    private const string AnsiNullsOffOnlyInTheTry =
        "BEGIN TRY SET ANSI_NULLS OFF; DECLARE @x INT = 1 / 0; SET ANSI_NULLS ON; END TRY BEGIN CATCH ";

    private const string CountNulls = "SELECT COUNT(*) FROM dbo.P AS p LEFT JOIN dbo.C AS c ON c.pid = p.id WHERE c.name = @n;";

    private const string TouchFiltered = "SELECT a FROM dbo.Filtered WHERE a > 0; INSERT INTO dbo.Filtered (a) VALUES (1); DELETE FROM dbo.Filtered; SELECT CONVERT(INT, SESSIONPROPERTY('ANSI_NULLS'));";

    internal static readonly ScriptCase[] Scripts =
    [
        new("OuterJoinStraight", ScriptConsumer.OuterJoin, "DECLARE @n VARCHAR(10); " + CountNulls, 0, true),
        new("OuterJoinCatch", ScriptConsumer.OuterJoin,
            "DECLARE @n VARCHAR(10), @x INT; BEGIN TRY SET ANSI_NULLS OFF; SET @x = 1 / 0; SET ANSI_NULLS ON; END TRY BEGIN CATCH PRINT 'c'; END CATCH; " + CountNulls, 1, false),
        new("OuterJoinLoop", ScriptConsumer.OuterJoin,
            "DECLARE @n VARCHAR(10), @i INT = 0; WHILE @i < 2 BEGIN IF @i = 1 SET ANSI_NULLS OFF; SET @i += 1; END; " + CountNulls, 1, false),
        new("SetOptionStraight", ScriptConsumer.SetOption, "SET ANSI_NULLS OFF; SELECT CONVERT(INT, SESSIONPROPERTY('ANSI_NULLS')); SELECT a FROM dbo.Filtered WHERE a > 0; INSERT INTO dbo.Filtered (a) VALUES (0);", 0, true),
        new("SetOptionCatch", ScriptConsumer.SetOption,
            "SET ANSI_NULLS OFF; BEGIN TRY SET ANSI_NULLS ON; DECLARE @x INT = 1 / 0; SET ANSI_NULLS OFF; END TRY BEGIN CATCH PRINT 'c'; END CATCH; " + TouchFiltered, 1, false),
        new("SetOptionLoop", ScriptConsumer.SetOption,
            "DECLARE @i INT = 0; WHILE @i < 1 BEGIN SET ANSI_NULLS OFF; SET @i += 1; END; SELECT CONVERT(INT, SESSIONPROPERTY('ANSI_NULLS')); SELECT a FROM dbo.Filtered WHERE a > 0; INSERT INTO dbo.Filtered (a) VALUES (0);", 0, false),
        new("EqualsNullStraight", ScriptConsumer.EqualsNull, CountEqualsNull, 0, true),
        new("EqualsNullLoop", ScriptConsumer.EqualsNull,
            "DECLARE @i INT = 0; WHILE @i < 2 BEGIN " + CountEqualsNull + " SET ANSI_NULLS OFF; SET @i += 1; END", 1, false),
        new("EqualsNullCatch", ScriptConsumer.EqualsNull, AnsiNullsOffOnlyInTheTry + CountEqualsNull + " END CATCH", 1, false),
        new("NotInStraight", ScriptConsumer.NotInNullableSubquery, CountNotIn, 0, true),
        new("NotInCatch", ScriptConsumer.NotInNullableSubquery, AnsiNullsOffOnlyInTheTry + "PRINT 'c'; END CATCH; " + CountNotIn, 1, false),
        new("NotInLoop", ScriptConsumer.NotInNullableSubquery,
            "DECLARE @i INT = 0; WHILE @i < 1 BEGIN SET ANSI_NULLS OFF; SET @i += 1; END; " + CountNotIn, 1, false),
        new("OuterJoinAnsiDefaultsOff", ScriptConsumer.OuterJoin, "SET ANSI_DEFAULTS OFF; DECLARE @n VARCHAR(10); " + CountNulls, 1, false),
        new("SetOptionAnsiDefaultsOff", ScriptConsumer.SetOption, "SET ANSI_DEFAULTS OFF; SELECT CONVERT(INT, SESSIONPROPERTY('ANSI_NULLS')); SELECT a FROM dbo.Filtered WHERE a > 0; INSERT INTO dbo.Filtered (a) VALUES (0);", -1, true),
        new("EqualsNullAnsiDefaultsOff", ScriptConsumer.EqualsNull, "SET ANSI_DEFAULTS OFF; " + CountEqualsNull, 1, false),
        new("EqualsNullAnsiDefaultsOffThenOn", ScriptConsumer.EqualsNull, "SET ANSI_DEFAULTS OFF; SET ANSI_DEFAULTS ON; SET IMPLICIT_TRANSACTIONS OFF; " + CountEqualsNull, 0, true),
        new("NotInAnsiDefaultsOff", ScriptConsumer.NotInNullableSubquery, "SET ANSI_DEFAULTS OFF; " + CountNotIn, 1, false),
    ];

    public static TheoryData<string> ScriptNames()
    {
        var data = new TheoryData<string>();
        foreach (var script in Scripts)
        {
            data.Add(script.Name);
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(ScriptNames))]
    public async Task TheAdHocScriptReadingAndTheEngineAgreeAboutAnsiNullsOnBothServers(string name)
    {
        var scriptCase = Scripts.Single(s => s.Name == name);
        Assert.NotEmpty(fixture.Servers);

        var parsed = SqlScriptParser.ParseText("script.sql", scriptCase.Script);
        var ddl = SqlScriptParser.ParseText("ddl.sql", SetOptionFlowFixture.Ddl);
        Assert.False(parsed.HasErrors || ddl.HasErrors);
        var catalog = CatalogBuilder.Build([ddl, parsed]);
        catalog.AddOrReplace(new CatalogTable(
            "dbo", "Filtered", CatalogTableKind.Table,
            [new CatalogColumn("a", new SqlType(SqlTypeCategory.Int), IsNullable: false, IsIdentity: false, IsComputed: false, IsPersisted: false)],
            [new CatalogIndex("IX_Filtered", CatalogIndexKind.Index, IsUnique: false, KeyColumns: ["a"], IncludedColumns: [], IsFiltered: true, FilterDefinition: "([a]>(0))")],
            SourcePath: "dbo.Filtered", SourceLine: 1));
        var reported = scriptCase.Consumer switch
        {
            ScriptConsumer.SetOption => SetOptionScanner.Scan(parsed, catalog).Any(f => f.Kind == SetOptionFindingKind.AnsiNullsOffBlocksIndexedFeature),
            ScriptConsumer.EqualsNull => DeprecatedSyntaxScanner.Scan(parsed, catalog).Any(f => f.Kind == DeprecatedSyntaxFindingKind.EqualsNullComparison),
            ScriptConsumer.NotInNullableSubquery => NotInNullableSubqueryScanner.Scan(parsed, catalog).Count > 0,
            _ => OuterJoinPredicateCollapseScanner.Scan(parsed, catalog).Count > 0,
        };
        Assert.True(scriptCase.Reported == reported, $"{name}: the scanner reported={reported}, expected {scriptCase.Reported}.");

        foreach (var server in fixture.Servers)
        {
            await using var connection = server.Connect();
            await connection.OpenAsync();
            await using var command = new SqlCommand(scriptCase.Script, connection);
            var observed = -1;
            var failed = false;
            try
            {
                await using var reader = await command.ExecuteReaderAsync();
                do
                {
                    while (await reader.ReadAsync())
                    {
                        observed = reader.GetInt32(0);
                    }
                }
                while (await reader.NextResultAsync());
            }
            catch (SqlException ex) when (ex.Number is 1934 or 8134)
            {
                failed = ex.Number == 1934;
            }

            Assert.True(scriptCase.Observed == observed, $"{name} on {server.Label}: observed {observed}, expected {scriptCase.Observed} (insert failed: {failed}).");
        }
    }

    [Fact]
    public async Task SetOptionScanner_FlowSensitiveIfElseAndUnreachableReturn_MatchSqlServer()
    {
        const string ifElseProc = """
            CREATE PROCEDURE dbo.SetOptionIfElse @flag BIT AS
            BEGIN
                IF @flag = 1
                    SET ANSI_WARNINGS OFF;
                ELSE
                    SET ANSI_WARNINGS ON;
                SELECT a FROM dbo.Filtered WHERE a > 0;
                UPDATE dbo.Filtered SET a = a WHERE a > 0;
            END
            """;

        const string returnProc = """
            CREATE PROCEDURE dbo.SetOptionAfterReturn AS
            BEGIN
                SET ANSI_WARNINGS OFF;
                RETURN;
                SELECT a FROM dbo.Filtered WHERE a > 0;
                UPDATE dbo.Filtered SET a = a WHERE a > 0;
            END
            """;

        var ddl = SqlScriptParser.ParseText("ddl.sql", SetOptionFlowFixture.Ddl);
        var p1 = SqlScriptParser.ParseText("dbo.SetOptionIfElse", ifElseProc);
        var p2 = SqlScriptParser.ParseText("dbo.SetOptionAfterReturn", returnProc);
        var catalog = CatalogBuilder.Build([ddl, p1, p2]);
        catalog.AddOrReplace(new CatalogTable(
            "dbo", "Filtered", CatalogTableKind.Table,
            [new CatalogColumn("a", new SqlType(SqlTypeCategory.Int), IsNullable: false, IsIdentity: false, IsComputed: false, IsPersisted: false)],
            [new CatalogIndex("IX_Filtered", CatalogIndexKind.Index, IsUnique: false, KeyColumns: ["a"], IncludedColumns: [], IsFiltered: true, FilterDefinition: "([a]>(0))")],
            SourcePath: "dbo.Filtered", SourceLine: 1));

        foreach (var server in fixture.Servers)
        {
            await using var conn = server.Connect();
            await conn.OpenAsync();
            await using (var create = new SqlCommand($"DROP PROCEDURE IF EXISTS dbo.SetOptionIfElse; EXEC(N'{ifElseProc.Replace("'", "''")}'); DROP PROCEDURE IF EXISTS dbo.SetOptionAfterReturn; EXEC(N'{returnProc.Replace("'", "''")}');", conn))
            {
                await create.ExecuteNonQueryAsync();
            }

            var ifElseFailed = false;
            try
            {
                await using var cmd = new SqlCommand("EXEC dbo.SetOptionIfElse @flag = 1;", conn);
                await cmd.ExecuteNonQueryAsync();
            }
            catch (SqlException ex) when (ex.Number == 1934)
            {
                ifElseFailed = true;
            }

            Assert.True(ifElseFailed, $"Expected Msg 1934 on {server.Label} when @flag = 1.");

            await using (var cmd = new SqlCommand("EXEC dbo.SetOptionAfterReturn;", conn))
            {
                await cmd.ExecuteNonQueryAsync();
            }
        }

        Assert.Single(SetOptionScanner.Scan(p1, catalog));
        Assert.Empty(SetOptionScanner.Scan(p2, catalog));
    }
}
