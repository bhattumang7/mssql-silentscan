using Microsoft.Data.SqlClient;
using SilentScan.Core.Catalog;
using SilentScan.Core.Lineage;
using SilentScan.Core.Parsing;
using SilentScan.Core.Predicates;

namespace SilentScan.Tests.Predicates;

public sealed class NumericRoundAbortFixture : ScannedDatabaseFixture
{
    private const string Ddl = """
        CREATE TABLE dbo.T (D2 DECIMAL(10,2) NULL, I INT NULL, M MONEY NULL);
        GO
        INSERT INTO dbo.T (D2, I, M) VALUES (1, 1, 1);
        GO
        CREATE PROCEDURE dbo.SetsRoundAbort AS BEGIN SET NUMERIC_ROUNDABORT ON; DECLARE @unused INT = 1; END
        GO
        """;

    protected override string Script => Ddl + "\n" + string.Concat(NumericRoundAbortEngineAgreementTests.Cases.Select(c =>
        $"CREATE PROCEDURE dbo.{c.Procedure} AS BEGIN {c.Body} END\nGO\n"));
}

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.WriteLossNumericScaleNarrowingRuleId)]
public sealed class NumericRoundAbortEngineAgreementTests(NumericRoundAbortFixture fixture) : IClassFixture<NumericRoundAbortFixture>
{
    internal enum Outcome
    {
        Raises,
        NullResult,
        Value,
    }

    internal sealed record RoundCase(string Name, string Body, Outcome Engine, bool? Reported = null)
    {
        public string Procedure => "Case_" + Name;

        public bool ExpectReported => Reported ?? Engine == Outcome.Value;
    }

    private const string FourDigits = "DECLARE @a DECIMAL(10,4) = 1.2345, @a6 DECIMAL(10,6) = 1.234567, @f FLOAT = 1.2345, @r REAL = 1.2345;";

    private const string WideDecimals = "DECLARE @p DECIMAL(38,10) = 1.2345678901, @q DECIMAL(38,10) = 2.5555555555;";

    private const string RoundAbortOn = "SET NUMERIC_ROUNDABORT ON;";

    private const string BothWarningsOff = "SET ANSI_WARNINGS OFF; SET ARITHABORT OFF;";

    private const string Reseed = "DELETE dbo.T;";

    internal static readonly RoundCase[] Cases =
    [
        new("StringLiteralColumnRoundAbortOn", $"{RoundAbortOn} {Reseed} INSERT dbo.T (D2) VALUES ('1.2345'); SELECT D2 FROM dbo.T;", Outcome.Raises),
        new("StringLiteralColumnRoundAbortOff", $"{Reseed} INSERT dbo.T (D2) VALUES ('1.2345'); SELECT D2 FROM dbo.T;", Outcome.Value),
        new("UnicodeStringLiteralColumnRoundAbortOn", $"{RoundAbortOn} {Reseed} INSERT dbo.T (D2) VALUES (N'1.2345'); SELECT D2 FROM dbo.T;", Outcome.Raises),
        new("StringLiteralVariableRoundAbortOn", $"{RoundAbortOn} DECLARE @x DECIMAL(10,2); SET @x = '1.2345'; SELECT @x;", Outcome.Raises),
        new("StringLiteralVariableRoundAbortOff", "DECLARE @x DECIMAL(10,2); SET @x = '1.2345'; SELECT @x;", Outcome.Value),
        new("StringLiteralUpdateRoundAbortOn", $"{Reseed} INSERT dbo.T (D2) VALUES (1); {RoundAbortOn} UPDATE dbo.T SET D2 = '1.2345'; SELECT D2 FROM dbo.T;", Outcome.Raises),
        new("StringLiteralUpdateRoundAbortOff", $"{Reseed} INSERT dbo.T (D2) VALUES (1); UPDATE dbo.T SET D2 = '1.2345'; SELECT D2 FROM dbo.T;", Outcome.Value),
        new("DecimalVariableColumnRoundAbortOn", $"{FourDigits} {RoundAbortOn} {Reseed} INSERT dbo.T (D2) VALUES (@a); SELECT D2 FROM dbo.T;", Outcome.Raises),
        new("DecimalVariableColumnRoundAbortOff", $"{FourDigits} {Reseed} INSERT dbo.T (D2) VALUES (@a); SELECT D2 FROM dbo.T;", Outcome.Value),
        new("DecimalVariableColumnRoundAbortOnThenOff", $"{FourDigits} {RoundAbortOn} SET NUMERIC_ROUNDABORT OFF; {Reseed} INSERT dbo.T (D2) VALUES (@a); SELECT D2 FROM dbo.T;", Outcome.Value),
        new("DecimalVariableColumnRoundAbortOffThenOn", $"{FourDigits} SET NUMERIC_ROUNDABORT OFF; {RoundAbortOn} {Reseed} INSERT dbo.T (D2) VALUES (@a); SELECT D2 FROM dbo.T;", Outcome.Raises),
        new("DecimalVariableColumnRoundAbortOnInOneBranch", $"{FourDigits} IF @@SPID > 0 {RoundAbortOn} {Reseed} INSERT dbo.T (D2) VALUES (@a); SELECT D2 FROM dbo.T;", Outcome.Raises),
        new("DecimalVariableColumnRoundAbortOnInABranchNotTaken", $"{FourDigits} IF @@SPID < 0 {RoundAbortOn} {Reseed} INSERT dbo.T (D2) VALUES (@a); SELECT D2 FROM dbo.T;", Outcome.Value, Reported: false),
        new("FloatVariableColumnRoundAbortOn", $"{FourDigits} {RoundAbortOn} {Reseed} INSERT dbo.T (D2) VALUES (@f); SELECT D2 FROM dbo.T;", Outcome.Value),
        new("RealVariableColumnRoundAbortOn", $"{FourDigits} {RoundAbortOn} {Reseed} INSERT dbo.T (D2) VALUES (@r); SELECT D2 FROM dbo.T;", Outcome.Value),
        new("DecimalVariableIntegerColumnRoundAbortOn", $"{FourDigits} {RoundAbortOn} {Reseed} INSERT dbo.T (I) VALUES (@a); SELECT I FROM dbo.T;", Outcome.Value),
        new("DecimalVariableMoneyColumnRoundAbortOn", $"{FourDigits} {RoundAbortOn} {Reseed} INSERT dbo.T (M) VALUES (@a6); SELECT M FROM dbo.T;", Outcome.Value),
        new("SelectAssignmentAfterWriteRoundAbortOn", $"{FourDigits} DECLARE @x DECIMAL(10,2); {Reseed} INSERT dbo.T (D2) VALUES (1); {RoundAbortOn} SELECT @x = @a; SELECT @x;", Outcome.Raises),
        new("DeclareInitializerRoundAbortOn", $"{FourDigits} {RoundAbortOn} DECLARE @x DECIMAL(10,2) = @a; SELECT @x;", Outcome.Raises),
        new("DecimalAssignmentBothWarningsOffRoundAbortOn", $"{FourDigits} {BothWarningsOff} {RoundAbortOn} DECLARE @x DECIMAL(10,2); SET @x = @a; SELECT @x;", Outcome.NullResult),
        new("StringAssignmentBothWarningsOffRoundAbortOn", $"{BothWarningsOff} {RoundAbortOn} DECLARE @x DECIMAL(10,2); SET @x = '1.2345'; SELECT @x;", Outcome.NullResult),
        new("MultiplyScaleCutRoundAbortOn", $"{WideDecimals} {RoundAbortOn} SELECT @p * @q;", Outcome.Raises),
        new("MultiplyScaleCutRoundAbortOff", $"{WideDecimals} SELECT @p * @q;", Outcome.Value),
        new("MultiplyScaleCutRoundAbortOnThenOff", $"{WideDecimals} {RoundAbortOn} SET NUMERIC_ROUNDABORT OFF; SELECT @p * @q;", Outcome.Value),
        new("MultiplyScaleCutRoundAbortOnInOneBranch", $"{WideDecimals} IF @@SPID > 0 {RoundAbortOn} SELECT @p * @q;", Outcome.Raises),
        new("MultiplyScaleCutRoundAbortOnInABranchNotTaken", $"{WideDecimals} IF @@SPID < 0 {RoundAbortOn} SELECT @p * @q;", Outcome.Value, Reported: false),
        new("MultiplyScaleCutRoundAbortOnAnsiWarningsOff", $"{WideDecimals} SET ANSI_WARNINGS OFF; {RoundAbortOn} SELECT @p * @q;", Outcome.NullResult),
        new("MultiplyScaleCutBothWarningsOffRoundAbortOn", $"{WideDecimals} {BothWarningsOff} {RoundAbortOn} SELECT @p * @q;", Outcome.NullResult),
        new("DivideScaleCutRoundAbortOn", $"{WideDecimals} {RoundAbortOn} SELECT @p / @q;", Outcome.Raises),
        new("DivideScaleCutRoundAbortOff", $"{WideDecimals} SELECT @p / @q;", Outcome.Value),
        new("DivideScaleCutBothWarningsOffRoundAbortOn", $"{WideDecimals} {BothWarningsOff} {RoundAbortOn} SELECT @p / @q;", Outcome.NullResult),
        new("MultiplyScaleCutInPredicateRoundAbortOn", $"{WideDecimals} {RoundAbortOn} SELECT 1 WHERE @p * @q > 0;", Outcome.Raises),
        new("MultiplyScaleCutAfterWriteRoundAbortOn", $"{WideDecimals} {Reseed} INSERT dbo.T (D2) VALUES (1); {RoundAbortOn} SELECT @p * @q;", Outcome.Raises),
        new("MultiplyScaleCutBeforeRoundAbortOn", $"{WideDecimals} SELECT @p * @q AS Product; {RoundAbortOn} SELECT 1;", Outcome.Value),
        new("MultiplyScaleCutInIfConditionRoundAbortOn", $"{WideDecimals} {RoundAbortOn} IF @p * @q > 0 SELECT 1;", Outcome.Raises),
        new("MultiplyScaleCutInTryBlockRoundAbortOn", $"{WideDecimals} {RoundAbortOn} BEGIN TRY SELECT @p * @q; END TRY BEGIN CATCH THROW; END CATCH", Outcome.Raises),
        new("MultiplyScaleCutInCatchBlockRoundAbortSetInTry", $"{WideDecimals} BEGIN TRY {RoundAbortOn} THROW 50000, 'x', 1; END TRY BEGIN CATCH SELECT @p * @q; END CATCH", Outcome.Raises),
        new("MultiplyScaleCutInCursorRoundAbortOn", $"{WideDecimals} DECLARE @v DECIMAL(38,10); {RoundAbortOn} DECLARE cur CURSOR LOCAL FOR SELECT @p * @q; OPEN cur; FETCH NEXT FROM cur INTO @v; CLOSE cur; DEALLOCATE cur;", Outcome.Raises),
        new("MultiplyScaleCutInLoopBodyRoundAbortSetLater", $"{WideDecimals} DECLARE @i INT = 0; WHILE @i < 2 BEGIN SELECT @p * @q; SET @i = @i + 1; {RoundAbortOn} END", Outcome.Raises),
        new("MultiplyScaleCutInLoopConditionRoundAbortSetInBody", $"{WideDecimals} DECLARE @i INT = 0; WHILE @i < 2 AND @p * @q > 0 BEGIN SET @i = @i + 1; {RoundAbortOn} END SELECT 1;", Outcome.Raises),
        new("DecimalVariableColumnInLoopBodyRoundAbortSetLater", $"{FourDigits} DECLARE @i INT = 0; {Reseed} WHILE @i < 2 BEGIN INSERT dbo.T (D2) VALUES (@a); SET @i = @i + 1; {RoundAbortOn} END", Outcome.Raises),
        new("MultiplyScaleCutAfterCalleeSetsRoundAbort", $"{WideDecimals} EXEC dbo.SetsRoundAbort; SELECT @p * @q;", Outcome.Value),
        new("TryCastDecimalRoundAbortOn", $"{FourDigits} {RoundAbortOn} SELECT TRY_CAST(@a AS DECIMAL(10,2));", Outcome.NullResult),
        new("TryConvertDecimalRoundAbortOn", $"{FourDigits} {RoundAbortOn} SELECT TRY_CONVERT(DECIMAL(10,2), @a);", Outcome.NullResult),
        new("TryCastStringRoundAbortOn", $"{RoundAbortOn} SELECT TRY_CAST('1.2345' AS DECIMAL(10,2));", Outcome.NullResult),
        new("TryConvertStringRoundAbortOn", $"{RoundAbortOn} SELECT TRY_CONVERT(DECIMAL(10,2), '1.2345');", Outcome.NullResult),
        new("ExplicitCastDecimalRoundAbortOn", $"{FourDigits} {RoundAbortOn} SELECT CAST(@a AS DECIMAL(10,2));", Outcome.Raises),
        new("ExplicitCastDecimalRoundAbortOff", $"{FourDigits} SELECT CAST(@a AS DECIMAL(10,2));", Outcome.Value, Reported: false),
        new("MultiplyScaleCutInIfConditionBeforeRoundAbortOn", $"{WideDecimals} IF @p * @q > 0 SELECT 1; {RoundAbortOn} SELECT 1;", Outcome.Value),
        new("MultiplyScaleCutInCursorRoundAbortOff", $"{WideDecimals} DECLARE @v DECIMAL(38,10); DECLARE cur CURSOR LOCAL FOR SELECT @p * @q; OPEN cur; FETCH NEXT FROM cur INTO @v; CLOSE cur; DEALLOCATE cur; SELECT @v;", Outcome.Value),
        new("MultiplyScaleCutRoundAbortOnInTheTakenBranchOffInTheOther", $"{WideDecimals} IF @@SPID > 0 BEGIN {RoundAbortOn} END ELSE BEGIN SET NUMERIC_ROUNDABORT OFF; END SELECT @p * @q;", Outcome.Raises),
        new("MultiplyScaleCutRoundAbortOffInTheTakenBranchOnInTheOther", $"{WideDecimals} IF @@SPID > 0 BEGIN SET NUMERIC_ROUNDABORT OFF; END ELSE BEGIN {RoundAbortOn} END SELECT @p * @q;", Outcome.Value, Reported: false),
        new("MultiplyScaleCutInsideBlockRoundAbortOn", $"{WideDecimals} BEGIN {RoundAbortOn} SELECT @p * @q; END", Outcome.Raises),
    ];

    private const string ModuleOperands = "DECLARE @p DECIMAL(38,10) = 1.2345678901, @q DECIMAL(38,10) = 2.5555555555;";

    internal sealed record BatchCase(string Name, string[] Batches, Outcome Engine, int Reported);

    internal static readonly BatchCase[] BatchCases =
    [
        new("SetInAnEarlierBatch", [RoundAbortOn, $"{ModuleOperands} SELECT @p * @q;"], Outcome.Raises, 0),
        new("SetOffInALaterBatch", [RoundAbortOn, "SET NUMERIC_ROUNDABORT OFF;", $"{ModuleOperands} SELECT @p * @q;"], Outcome.Value, 1),
        new("SetInABatchAfterTheStatement", [$"{ModuleOperands} SELECT @p * @q;", RoundAbortOn, "SELECT 1;"], Outcome.Value, 1),
        new("TriggerThatSetsRoundAbort",
            ["CREATE TABLE dbo.TriggerOn (i INT);", $"CREATE TRIGGER dbo.TriggerOnInsert ON dbo.TriggerOn AFTER INSERT AS BEGIN {ModuleOperands} {RoundAbortOn} SELECT @p * @q; END", "INSERT INTO dbo.TriggerOn (i) VALUES (1);"],
            Outcome.Raises, 0),
        new("TriggerWithoutTheSetting",
            ["CREATE TABLE dbo.TriggerOff (i INT);", $"CREATE TRIGGER dbo.TriggerOffInsert ON dbo.TriggerOff AFTER INSERT AS BEGIN {ModuleOperands} SELECT @p * @q; END", "INSERT INTO dbo.TriggerOff (i) VALUES (1);"],
            Outcome.Value, 1),
        new("FunctionCalledWithoutTheSetting",
            [$"CREATE FUNCTION dbo.ScaleCutPlain () RETURNS DECIMAL(38,10) AS BEGIN {ModuleOperands} RETURN @p * @q; END", "SELECT dbo.ScaleCutPlain() OPTION (MAXDOP 1);"],
            Outcome.Value, 1),
        new("KnownLimitFunctionCalledUnderTheCallersSetting",
            [RoundAbortOn, $"CREATE FUNCTION dbo.ScaleCutInherited () RETURNS DECIMAL(38,10) WITH INLINE = OFF AS BEGIN {ModuleOperands} RETURN @p * @q; END", "SELECT dbo.ScaleCutInherited();"],
            Outcome.Raises, 1),
        new("SecondModuleKeepsItsOwnSetting",
            [
                $"CREATE PROCEDURE dbo.SetsFirst AS BEGIN {ModuleOperands} {RoundAbortOn} SELECT 1; END",
                $"CREATE PROCEDURE dbo.UsesSecond AS BEGIN {ModuleOperands} SELECT @p * @q; END",
                "EXEC dbo.SetsFirst; EXEC dbo.UsesSecond;",
            ],
            Outcome.Value, 1),
    ];

    public static TheoryData<string> BatchCaseNames()
    {
        var data = new TheoryData<string>();
        foreach (var batchCase in BatchCases)
        {
            data.Add(batchCase.Name);
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(BatchCaseNames))]
    public async Task ScaleCutsAcrossBatchesAndModuleKindsFollowTheSettingThatTheScriptShowsOnBothServers(string name)
    {
        var batchCase = BatchCases.Single(c => c.Name == name);
        Assert.NotEmpty(fixture.Servers);

        var parsed = SqlScriptParser.ParseText("script.sql", string.Join("\nGO\n", batchCase.Batches));
        Assert.False(parsed.HasErrors, string.Join("; ", parsed.Errors.Select(e => e.Message)));
        var catalog = CatalogBuilder.Build([parsed]);
        var reported = TypedPredicateExtractor.Extract(parsed, catalog, LineageResolver.Resolve(catalog, [parsed])).WriteLossFindings
            .Count(f => f.Kind == WriteLossKind.DecimalScaleCut);
        Assert.True(batchCase.Reported == reported, $"{name}: the scanner reported {reported} scale cut(s), expected {batchCase.Reported}.");

        foreach (var server in fixture.Servers)
        {
            await using var connection = server.Connect();
            await connection.OpenAsync();
            var outcome = Outcome.Value;
            try
            {
                foreach (var batch in batchCase.Batches)
                {
                    await using var command = new SqlCommand(batch, connection);
                    await using var reader = await command.ExecuteReaderAsync();
                    do
                    {
                        while (await reader.ReadAsync())
                        {
                        }
                    }
                    while (await reader.NextResultAsync());
                }
            }
            catch (SqlException ex) when (ex.Number == 8115)
            {
                outcome = Outcome.Raises;
            }

            Assert.True(batchCase.Engine == outcome, $"{name} on {server.Label}: the engine produced {outcome}, expected {batchCase.Engine}.");

            await using var cleanup = new SqlCommand(
                "DROP TABLE IF EXISTS dbo.TriggerOn; DROP TABLE IF EXISTS dbo.TriggerOff; DROP FUNCTION IF EXISTS dbo.ScaleCutPlain; DROP FUNCTION IF EXISTS dbo.ScaleCutInherited; DROP PROCEDURE IF EXISTS dbo.SetsFirst; DROP PROCEDURE IF EXISTS dbo.UsesSecond;",
                connection);
            await cleanup.ExecuteNonQueryAsync();
        }
    }

    public static TheoryData<string> CaseNames()
    {
        var data = new TheoryData<string>();
        foreach (var roundCase in Cases)
        {
            data.Add(roundCase.Name);
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(CaseNames))]
    public async Task ScannerReportsTheLossOnlyWhereTheEngineSilentlyKeepsTheRoundedValueOnBothServers(string name)
    {
        var roundCase = Cases.Single(c => c.Name == name);
        Assert.NotEmpty(fixture.Servers);

        foreach (var server in fixture.Servers)
        {
            var outcome = await RunAsync(server, roundCase);
            Assert.True(
                roundCase.Engine == outcome,
                $"{name} on {server.Label}: the engine produced {outcome}, expected {roundCase.Engine}.");
        }

        foreach (var server in fixture.Servers)
        {
            var findings = server.Report.FindingsByRuleId.Values.SelectMany(f => f).OfType<WriteLossFinding>()
                .Where(f => f.Kind != WriteLossKind.TryConversionNullUnderNumericRoundAbort)
                .Where(f => ScannedDatabaseFixture.NamesProcedure(f.SourcePath, roundCase.Procedure))
                .ToList();
            Assert.True(
                roundCase.ExpectReported == findings.Count > 0,
                $"{name}: the scanner reported {findings.Count} write-loss finding(s) ({string.Join(", ", findings.Select(f => $"{f.Kind}@{f.Line}:{f.ColumnPosition}"))}), expected reported={roundCase.ExpectReported}.");
            var published = ScannedDatabaseFixture.PublishedLocations(server.Report, id => id.StartsWith("silentscan/write-loss/", StringComparison.Ordinal) && id != FindingRuleIds.WriteLossTryConversionRoundAbortRuleId);
            Assert.Equal(roundCase.ExpectReported, published.Any(m => ScannedDatabaseFixture.NamesProcedure(m, roundCase.Procedure)));
        }
    }

    private static async Task<Outcome> RunAsync(ScannedServer server, RoundCase roundCase)
    {
        await using var connection = server.Connect();
        await connection.OpenAsync();
        await using var command = new SqlCommand($"EXEC dbo.{roundCase.Procedure};", connection) { CommandTimeout = 60 };
        try
        {
            await using var reader = await command.ExecuteReaderAsync();
            object? first = null;
            var captured = false;
            do
            {
                while (await reader.ReadAsync())
                {
                    if (!captured && reader.FieldCount > 0)
                    {
                        first = reader.GetValue(0);
                        captured = true;
                    }
                }
            }
            while (await reader.NextResultAsync());

            return first is null or DBNull ? Outcome.NullResult : Outcome.Value;
        }
        catch (SqlException ex) when (ex.Number == 8115)
        {
            return Outcome.Raises;
        }
    }
}
