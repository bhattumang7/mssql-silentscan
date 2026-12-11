using SilentScan.Core.Catalog;
using SilentScan.Core.Lineage;
using SilentScan.Core.Parsing;
using SilentScan.Core.Predicates;

namespace SilentScan.Tests.Integration;

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.NotInNullableSubqueryRuleId)]
public sealed class SelectIntoNullabilityOracleTests : EngineDivergenceOracleTestBase
{

    private const string Sources = """
        CREATE TABLE dbo.A (Id INT NOT NULL, N INT NULL, S VARCHAR(10) NOT NULL, I INT IDENTITY);
        GO
        CREATE TABLE dbo.C (Id INT NOT NULL);
        GO
        CREATE VIEW dbo.V AS SELECT Id, N FROM dbo.A;
        GO
        """;

    private static DatabaseCatalog Analyze(string sql)
    {
        var result = SqlScriptParser.ParseText("test.sql", sql);
        Assert.False(result.HasErrors, string.Join("; ", result.Errors.Select(e => e.Message)));
        var catalog = CatalogBuilder.Build([result]);
        var lineage = LineageResolver.Resolve(catalog, [result]);
        SelectIntoLineagePass.Apply(catalog, lineage, [result]);
        return catalog;
    }

    [Theory]
    [InlineData("SELECT Id, N, S, I INTO dbo.T FROM dbo.A")]
    [InlineData("SELECT * INTO dbo.T FROM dbo.A")]
    [InlineData("SELECT a.Id AS Kept, (a.Id) AS Wrapped INTO dbo.T FROM dbo.A a")]
    [InlineData("SELECT Id, N INTO dbo.T FROM dbo.V")]
    [InlineData("SELECT * INTO dbo.T FROM (SELECT Id, N FROM dbo.A) d")]
    [InlineData("WITH x AS (SELECT Id, N FROM dbo.A) SELECT Id, N INTO dbo.T FROM x")]
    [InlineData("SELECT 1 AS L, 'x' AS Str, NULL AS Nothing INTO dbo.T")]
    [InlineData("SELECT ISNULL(N, 0) AS Filled, ISNULL(N, N) AS Unfilled, ISNULL(N, Id) AS FromColumn, ISNULL(Id, N) AS FirstNotNull INTO dbo.T FROM dbo.A")]
    [InlineData("SELECT COALESCE(N, 0) AS A, COALESCE(Id, N) AS B INTO dbo.T FROM dbo.A")]
    [InlineData("SELECT CASE WHEN N > 0 THEN Id ELSE 0 END AS Complete, CASE WHEN N > 0 THEN Id END AS Partial, CASE N WHEN 1 THEN Id ELSE N END AS Mixed, IIF(N > 0, 1, 2) AS Both INTO dbo.T FROM dbo.A")]
    [InlineData("SELECT Id + 1 AS Sum, CAST(Id AS BIGINT) AS Wide INTO dbo.T FROM dbo.A")]
    [InlineData("SELECT a.Id, c.Id AS Other INTO dbo.T FROM dbo.A a LEFT JOIN dbo.C c ON c.Id = a.Id")]
    [InlineData("SELECT a.Id, c.Id AS Other INTO dbo.T FROM dbo.C c RIGHT JOIN dbo.A a ON c.Id = a.Id")]
    [InlineData("SELECT a.Id, c.Id AS Other, ISNULL(c.Id, a.N) AS Patched INTO dbo.T FROM dbo.A a FULL JOIN dbo.C c ON c.Id = a.Id")]
    [InlineData("SELECT a.Id, x.Id AS Applied INTO dbo.T FROM dbo.A a OUTER APPLY (SELECT Id FROM dbo.C c WHERE c.Id = a.Id) x")]
    [InlineData("SELECT Id INTO dbo.T FROM dbo.A UNION ALL SELECT Id FROM dbo.C")]
    [InlineData("SELECT Id INTO dbo.T FROM dbo.A UNION ALL SELECT N FROM dbo.A")]
    [InlineData("SELECT Id INTO dbo.T FROM dbo.A GROUP BY ROLLUP (Id)")]
    [InlineData("SELECT Id INTO dbo.T FROM dbo.A GROUP BY Id")]
    [InlineData("SELECT N INTO dbo.T FROM dbo.A WHERE N IS NOT NULL")]
    [InlineData("SELECT S + 'z' AS A, S + S AS B, 'a' + N'b' AS C, (S) + ('z') AS D, ISNULL(NULL, 'a') + S AS E, S COLLATE Latin1_General_BIN AS F INTO dbo.T FROM dbo.A")]
    [InlineData("SELECT S + NULL AS A, S + CAST(Id AS VARCHAR(10)) AS B, Id + Id AS C, 1 + 1 AS D INTO dbo.T FROM dbo.A")]
    [InlineData("SELECT CONCAT(S, N) AS A, CONCAT_WS(',', NULL, NULL) AS B, CONCAT(S, 'z') + S AS C INTO dbo.T FROM dbo.A")]
    [InlineData("SELECT GETDATE() AS A, GETUTCDATE() AS B, SYSDATETIME() AS C, SYSUTCDATETIME() AS D, SYSDATETIMEOFFSET() AS E, CURRENT_TIMESTAMP AS F, PI() AS G INTO dbo.T")]
    [InlineData("SELECT @@SPID AS A, @@ROWCOUNT AS B, @@ERROR AS C, @@TRANCOUNT AS D, @@IDENTITY AS E, @@VERSION AS F INTO dbo.T")]
    [InlineData("SELECT NEWID() AS A, DB_NAME() AS B, SUSER_SNAME() AS C, CURRENT_USER AS D, LEN('a') AS E, ABS(-1) AS F INTO dbo.T")]
    [InlineData("SELECT @@CONNECTIONS AS CONNECTIONS_, @@CPU_BUSY AS CPU_BUSY_, @@CURSOR_ROWS AS CURSOR_ROWS_, @@DATEFIRST AS DATEFIRST_, @@DBTS AS DBTS_, @@ERROR AS ERROR_, @@FETCH_STATUS AS FETCH_STATUS_, @@IDENTITY AS IDENTITY_, @@IDLE AS IDLE_, @@IO_BUSY AS IO_BUSY_, @@LANGID AS LANGID_, @@LANGUAGE AS LANGUAGE_, @@LOCK_TIMEOUT AS LOCK_TIMEOUT_, @@MAX_CONNECTIONS AS MAX_CONNECTIONS_, @@MAX_PRECISION AS MAX_PRECISION_, @@NESTLEVEL AS NESTLEVEL_, @@OPTIONS AS OPTIONS_, @@PACKET_ERRORS AS PACKET_ERRORS_, @@PACK_RECEIVED AS PACK_RECEIVED_, @@PACK_SENT AS PACK_SENT_, @@PROCID AS PROCID_, @@REMSERVER AS REMSERVER_, @@ROWCOUNT AS ROWCOUNT_, @@SERVERNAME AS SERVERNAME_, @@SERVICENAME AS SERVICENAME_, @@SPID AS SPID_, @@TEXTSIZE AS TEXTSIZE_, @@TIMETICKS AS TIMETICKS_, @@TOTAL_ERRORS AS TOTAL_ERRORS_, @@TOTAL_READ AS TOTAL_READ_, @@TOTAL_WRITE AS TOTAL_WRITE_, @@TRANCOUNT AS TRANCOUNT_, @@VERSION AS VERSION_, @@MICROSOFTVERSION AS MICROSOFTVERSION_ INTO dbo.T")]
    [InlineData("SELECT HOST_ID() AS A, ROWCOUNT_BIG() AS B, MIN_ACTIVE_ROWVERSION() AS C, CURRENT_REQUEST_ID() AS D INTO dbo.T")]
    [InlineData("SELECT CEILING(Id) AS A, FLOOR(Id) AS B, RADIANS(Id) AS C, SIGN(Id) AS D, ROUND(Id, 1) AS E, GREATEST(Id, I) AS F, LEAST(Id, I) AS G, DATEFROMPARTS(2000, 1, Id) AS H INTO dbo.T FROM dbo.A")]
    [InlineData("SELECT CEILING(N) AS A, FLOOR(N) AS B, RADIANS(N) AS C, SIGN(N) AS D, ROUND(N, 1) AS E, GREATEST(N, Id) AS F, LEAST(Id, N) AS G, DATEFROMPARTS(2000, 1, N) AS H INTO dbo.T FROM dbo.A")]
    [InlineData("SELECT -1 AS A, +Id AS B, ~Id AS C, -Id AS D INTO dbo.T FROM dbo.A")]
    [InlineData("SELECT IDENTITY(INT, 1, 1) AS IdCol, Id INTO dbo.T FROM dbo.A")]
    public async Task SelectInto_ColumnNullability_MatchesTheEngine(string statement)
    {
        await DeploySourcesAsync();
        await ExecuteAsync(statement);
        var engine = await RowsAsync("SELECT name, is_nullable FROM sys.columns WHERE object_id = OBJECT_ID('dbo.T') ORDER BY column_id;");

        var table = Analyze($"{Sources}\n{statement};").Find("dbo.T")!;

        Assert.Equal(
            engine.Select(row => ((string)row[0]!, (bool)row[1]!)),
            table.Columns.Select(c => (c.Name, c.IsNullable)));
    }

    [Fact]
    public async Task SelectInto_IntoATemporaryTableInAProcedure_CarriesTheSameNullability()
    {
        await DeploySourcesAsync();
        const string procedure = "CREATE PROCEDURE dbo.P AS BEGIN SELECT Id, N, S + 'z' AS Z INTO #t FROM dbo.A; SELECT name, is_nullable FROM tempdb.sys.columns WHERE object_id = OBJECT_ID('tempdb..#t') ORDER BY column_id; END";
        await ExecuteAsync(procedure);
        var engine = await RowsAsync("EXEC dbo.P;");

        var table = Analyze($"{Sources}\n{procedure}").Find("#t", "dbo.P")!;

        Assert.Equal(
            engine.Select(row => ((string)row[0]!, (bool)row[1]!)),
            table.Columns.Select(c => (c.Name, c.IsNullable)));
    }

    [Theory]
    [InlineData("Id", false)]
    [InlineData("N", true)]
    public async Task NotIn_OverACopiedColumn_LosesRows_OnlyWhenTheCopyIsNullable(string column, bool trapped)
    {
        await DeploySourcesAsync();
        await ExecuteAsync("INSERT dbo.A (Id, N, S) VALUES (1, NULL, 'x'); INSERT dbo.C VALUES (2);");
        var copy = $"SELECT {column} AS K INTO dbo.T FROM dbo.A";
        await ExecuteAsync(copy);
        const string probe = "SELECT Id FROM dbo.C WHERE Id NOT IN (SELECT K FROM dbo.T)";

        Assert.Equal(trapped, (await RowsAsync(probe + ";")).Count == 0);

        var result = SqlScriptParser.ParseText("test.sql", $"{Sources}\n{copy};\nGO\n{probe};");
        var catalog = CatalogBuilder.Build([result]);
        SelectIntoLineagePass.Apply(catalog, LineageResolver.Resolve(catalog, [result]), [result]);
        Assert.Equal(trapped, NotInNullableSubqueryScanner.Scan(result, catalog).Count > 0);
    }

    private async Task DeploySourcesAsync()
    {
        foreach (var batch in Sources.Split("GO", StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            await ExecuteAsync(batch);
        }
    }
}
