using Microsoft.Data.SqlClient;
using SilentScan.Core.Predicates;
using SilentScan.Tests.Predicates;
using SilentScan.Verify.Oracle;

namespace SilentScan.Tests.Integration;

[Trait("Category", "Oracle")]
public sealed class ForcedSerialVerifierStatementFormTests(ForcedSerialHintDockerDatabase database) : IClassFixture<ForcedSerialHintDockerDatabase>
{
    private const string Declaration = "DECLARE @t TABLE (Grp INT, Cnt INT);";

    private const string Source = "SELECT a.Grp, COUNT(*) FROM dbo.BigTable a JOIN dbo.BigTable b ON a.Id = b.Id + 0 GROUP BY a.Grp OPTION (MAXDOP 0);";

    private const string HeavyInsert = "INSERT INTO @t (Grp, Cnt) " + Source;

    private const string DeleteSource = "FROM dbo.Work b JOIN (SELECT Grp, COUNT(*) AS c FROM dbo.BigTable GROUP BY Grp) g ON b.Grp = g.Grp WHERE g.c > 0";

    private const string OutputDelete = "DELETE b OUTPUT deleted.Id " + DeleteSource + " OPTION (MAXDOP 0);";

    private async Task<EngineVerification> JudgeAsync(ForcedSerialFindingKind kind, string detail, string body)
    {
        var procedure = $"dbo.VerifierForm_{Guid.NewGuid():N}";
        await RunAsync($"CREATE PROCEDURE {procedure} AS BEGIN {body} END;");
        try
        {
            IRuleVerifier verifier = kind == ForcedSerialFindingKind.TableVariableModification ? new TableVariableModificationVerifier() : new OutputReturnedToClientVerifier();
            var finding = new ForcedSerialFinding(kind, procedure, procedure, 1, 1, detail);
            return await verifier.VerifyAsync(database.Server, database.Database, finding, $"EXEC {procedure};");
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

    private Task<EngineVerification> TableVariableAsync(string body) => JudgeAsync(ForcedSerialFindingKind.TableVariableModification, "@t", body);

    private Task<EngineVerification> OutputAsync(string body) => JudgeAsync(ForcedSerialFindingKind.OutputReturnedToClient, "OUTPUT deleted.Id", body);

    private static void Expect(EngineVerdict expected, EngineVerification result) =>
        Assert.True(result.Verdict == expected, $"{result.Verdict}: {result.Detail}");

    [Fact]
    public async Task TableVariableInsertAlone_IsConfirmed() =>
        Expect(EngineVerdict.Confirmed, await TableVariableAsync($"{Declaration} {HeavyInsert}"));

    [Fact]
    public async Task TableVariableNextToAnAliasedUpdate_IsNotDecided() =>
        Expect(EngineVerdict.NotDecided, await TableVariableAsync($"{Declaration} {HeavyInsert} UPDATE x SET Cnt = 0 FROM @t x;"));

    [Fact]
    public async Task TableVariableNextToAnAliasedDelete_IsNotDecided() =>
        Expect(EngineVerdict.NotDecided, await TableVariableAsync($"{Declaration} {HeavyInsert} DELETE x FROM @t x;"));

    [Fact]
    public async Task TableVariableNextToAVariableWhoseNameItPrefixes_IsStillJudged() =>
        Expect(EngineVerdict.Confirmed, await TableVariableAsync($"{Declaration} DECLARE @t2 TABLE (Grp INT); INSERT INTO @t2 (Grp) SELECT 1; {HeavyInsert}"));

    [Fact]
    public async Task TableVariableReadByAnotherModification_IsNotDecided() =>
        Expect(EngineVerdict.NotDecided, await TableVariableAsync($"{Declaration} CREATE TABLE #sink (Grp INT); {HeavyInsert} INSERT INTO #sink (Grp) SELECT Grp FROM @t;"));

    [Fact]
    public async Task TableVariableInAModuleThatAlreadyHasTheTemporaryTable_IsNotDecided() =>
        Expect(EngineVerdict.NotDecided, await TableVariableAsync($"CREATE TABLE #t (Id INT); {Declaration} {HeavyInsert}"));

    [Fact]
    public async Task TableVariableNamedInAStringLiteralModification_IsNotDecided() =>
        Expect(EngineVerdict.NotDecided, await TableVariableAsync($"{Declaration} SELECT TOP (1) 'INSERT INTO @t' AS Text FROM dbo.Work; {HeavyInsert}"));

    [Fact]
    public async Task TableVariableNamedOnlyInAComment_IsStillJudged() =>
        Expect(EngineVerdict.Confirmed, await TableVariableAsync($"{Declaration} /* INSERT INTO @t */ {HeavyInsert}"));

    [Fact]
    public async Task OutputDeleteAlone_IsConfirmed() =>
        Expect(EngineVerdict.Confirmed, await OutputAsync(OutputDelete));

    [Fact]
    public async Task OutputClauseRepeatedInAnotherStatement_IsNotDecided() =>
        Expect(EngineVerdict.NotDecided, await OutputAsync(OutputDelete + OutputDelete.Replace("g.c > 0", "g.c > 1", StringComparison.Ordinal)));

    [Fact]
    public async Task OutputClauseExtendedInAnotherStatement_IsNotDecided() =>
        Expect(EngineVerdict.NotDecided, await OutputAsync(OutputDelete + OutputDelete.Replace("deleted.Id", "deleted.Id AS Other", StringComparison.Ordinal).Replace("g.c > 0", "g.c > 1", StringComparison.Ordinal)));

    [Fact]
    public async Task OutputOfAnotherColumn_IsStillJudgedApart() =>
        Expect(EngineVerdict.Confirmed, await OutputAsync(OutputDelete + OutputDelete.Replace("deleted.Id", "deleted.Grp", StringComparison.Ordinal).Replace("g.c > 0", "g.c > 1", StringComparison.Ordinal)));
}
