using SilentScan.Core.Catalog;
using SilentScan.Core.Parsing;
using SilentScan.Tests.Support;

namespace SilentScan.Tests.Catalog;

[Trait("Category", "Oracle")]
public sealed class ScalarUdfInlineabilityBlockerOracleTests : OracleTestFixture
{
    protected override string Ddl => """
        CREATE PARTITION FUNCTION pf_Test (INT) AS RANGE LEFT FOR VALUES (1, 10);
        GO
        CREATE TABLE dbo.Anchor (Id INT NOT NULL);
        GO
        CREATE FUNCTION dbo.fn_Base (@x INT) RETURNS INT AS BEGIN RETURN @x; END
        GO
        """;

    [Theory]
    [InlineData("while", "DECLARE @i INT = 0; WHILE @i < 3 SET @i += 1; RETURN @i;")]
    [InlineData("cursor", "DECLARE @v INT = 0; DECLARE c CURSOR LOCAL FOR SELECT Id FROM dbo.Anchor; OPEN c; FETCH NEXT FROM c INTO @v; CLOSE c; DEALLOCATE c; RETURN @v;")]
    [InlineData("tablevar", "DECLARE @t TABLE (a INT); INSERT @t VALUES (1); RETURN (SELECT COUNT(*) FROM @t);")]
    [InlineData("subquery", "RETURN (SELECT COUNT(*) FROM dbo.Anchor WHERE Id = @x);")]
    [InlineData("assignselect", "DECLARE @v INT; SELECT @v = MAX(Id) FROM dbo.Anchor; RETURN @v;")]
    [InlineData("assignselect_order", "DECLARE @v INT = 0; SELECT @v = @v + Id FROM dbo.Anchor ORDER BY Id; RETURN @v;")]
    [InlineData("multireturn", "IF @x > 0 RETURN 1; RETURN 0;")]
    [InlineData("goto", "DECLARE @v INT = 0; GOTO done; SET @v = 1; done: RETURN @v;")]
    [InlineData("topselect", "RETURN (SELECT TOP (1) Id FROM dbo.Anchor ORDER BY Id);")]
    [InlineData("window", "RETURN (SELECT TOP (1) ROW_NUMBER() OVER (ORDER BY Id) FROM dbo.Anchor);")]
    [InlineData("forxml", "DECLARE @s VARCHAR(100) = (SELECT CAST(Id AS VARCHAR(10)) + ',' FROM dbo.Anchor FOR XML PATH('')); RETURN LEN(@s);")]
    [InlineData("stringagg", "RETURN (SELECT LEN(STRING_AGG(CAST(Id AS VARCHAR(10)), ',')) FROM dbo.Anchor);")]
    [InlineData("udfcall", "RETURN dbo.fn_Base(@x) + 1;")]
    [InlineData("xmlvalue", "DECLARE @d XML = '<a>1</a>'; RETURN @d.value('(/a)[1]', 'int');")]
    [InlineData("xmlexist", "DECLARE @d XML = '<a>1</a>'; RETURN @d.exist('/a');")]
    [InlineData("getdate", "RETURN DATEPART(YEAR, GETDATE());")]
    [InlineData("case", "RETURN CASE WHEN @x > 0 THEN 1 ELSE 0 END;")]
    [InlineData("coalesce", "RETURN COALESCE(@x, 0);")]
    [InlineData("exists", "RETURN CASE WHEN EXISTS (SELECT 1 FROM dbo.Anchor) THEN 1 ELSE 0 END;")]
    [InlineData("setonly", "DECLARE @v INT; SET @v = @x * 2; RETURN @v;")]
    [InlineData("ifelse", "DECLARE @v INT; IF @x > 0 SET @v = 1; ELSE SET @v = 2; RETURN @v;")]
    [InlineData("nested_if_ret", "IF @x > 0 BEGIN IF @x > 5 RETURN 2; RETURN 1; END RETURN 0;")]
    [InlineData("convertdate", "RETURN DATEPART(YEAR, CONVERT(DATETIME, '2020-01-01'));")]
    [InlineData("random", "RETURN ABS(CHECKSUM(@x));")]
    [InlineData("openjson", "RETURN (SELECT COUNT(*) FROM OPENJSON('[1,2]'));")]
    [InlineData("userinline", "DECLARE @v INT = (SELECT MAX(Id) FROM dbo.Anchor); RETURN @v;")]
    [InlineData("scopeid", "RETURN CAST(SCOPE_IDENTITY() AS INT);")]
    [InlineData("rowcount", "RETURN @@ROWCOUNT;")]
    [InlineData("pivot", "RETURN (SELECT COUNT(*) FROM (SELECT Id, 1 AS k FROM dbo.Anchor) s PIVOT (COUNT(k) FOR Id IN ([1],[2])) p);")]
    [InlineData("groupby", "RETURN (SELECT TOP (1) COUNT(*) FROM dbo.Anchor GROUP BY Id);")]
    [InlineData("union", "RETURN (SELECT COUNT(*) FROM (SELECT Id FROM dbo.Anchor UNION SELECT Id FROM dbo.Anchor) u);")]
    [InlineData("rangepartition", "RETURN $PARTITION.pf_Test(@x);")]
    public async Task WhenTheScannerPredictsABlocker_TheEngineReportsTheFunctionAsNotInlineable(string name, string body)
    {
        var ddl = $"CREATE FUNCTION dbo.fn_Probe (@x INT) RETURNS INT AS BEGIN {body} END";
        await ExecuteAsync(ddl);
        var engineInlineable = await ScalarAsync<int>("SELECT CAST(is_inlineable AS INT) FROM sys.sql_modules WHERE object_id = OBJECT_ID('dbo.fn_Probe');");

        var parsed = SqlScriptParser.ParseText("test.sql", Ddl + Environment.NewLine + ddl);
        Assert.False(parsed.HasErrors, string.Join("; ", parsed.Errors.Select(e => e.Message)));
        var catalog = CatalogBuilder.Build([parsed]);
        var predictedBlocker = catalog.TryGetScalarUdfInfo("dbo.fn_Probe", out var info) ? info!.InlineabilityBlocker : null;

        Assert.True(
            predictedBlocker is null || engineInlineable == 0,
            $"{name}: scanner predicts blocker '{predictedBlocker}' but engine is_inlineable = {engineInlineable}");
    }

    [Theory]
    [InlineData("RETURN DATEDIFF(DAY, {fn CURDATE()}, CAST(@x AS DATETIME));", false)]
    [InlineData("RETURN DATEDIFF(SECOND, {fn CURTIME()}, CAST(@x AS DATETIME));", false)]
    [InlineData("RETURN DATEDIFF(DAY, {fn NOW()}, CAST(@x AS DATETIME));", false)]
    [InlineData("RETURN {fn DAYOFWEEK(CAST(@x AS DATETIME))};", true)]
    public async Task OdbcTimeFunctions_BlockInliningExactlyWhereTheEngineDoes(string body, bool inlineable)
    {
        var ddl = $"CREATE FUNCTION dbo.fn_OdbcProbe (@x INT) RETURNS INT AS BEGIN {body} END";
        await ExecuteAsync(ddl);
        var engineInlineable = await ScalarAsync<int>("SELECT CAST(is_inlineable AS INT) FROM sys.sql_modules WHERE object_id = OBJECT_ID('dbo.fn_OdbcProbe');");
        Assert.Equal(inlineable, engineInlineable == 1);

        var parsed = SqlScriptParser.ParseText("test.sql", Ddl + Environment.NewLine + ddl);
        Assert.False(parsed.HasErrors, string.Join("; ", parsed.Errors.Select(e => e.Message)));
        var catalog = CatalogBuilder.Build([parsed]);
        var predictedBlocker = catalog.TryGetScalarUdfInfo("dbo.fn_OdbcProbe", out var info) ? info!.InlineabilityBlocker : null;

        Assert.Equal(inlineable, predictedBlocker is null);
    }

    [Fact]
    public async Task SyntacticBlockNestingOver32_IsInlineableInEngineAndNotBlockedByScanner()
    {
        var open = string.Concat(Enumerable.Repeat("BEGIN ", 34));
        var close = string.Concat(Enumerable.Repeat("END ", 34));
        var body = $"{open}RETURN @x;{close}";
        var ddl = $"CREATE FUNCTION dbo.fn_DeepBlock (@x INT) RETURNS INT AS BEGIN {body} END";
        await ExecuteAsync(ddl);
        var engineInlineable = await ScalarAsync<int>("SELECT CAST(is_inlineable AS INT) FROM sys.sql_modules WHERE object_id = OBJECT_ID('dbo.fn_DeepBlock');");
        Assert.Equal(1, engineInlineable);

        var parsed = SqlScriptParser.ParseText("test.sql", Ddl + Environment.NewLine + ddl);
        Assert.False(parsed.HasErrors, string.Join("; ", parsed.Errors.Select(e => e.Message)));
        var catalog = CatalogBuilder.Build([parsed]);
        var predictedBlocker = catalog.TryGetScalarUdfInfo("dbo.fn_DeepBlock", out var info) ? info!.InlineabilityBlocker : null;

        Assert.Null(predictedBlocker);
    }

    [Theory]
    [InlineData("RETURN (SELECT TOP (@x) COUNT(*) FROM dbo.Anchor);", true)]
    [InlineData("RETURN (SELECT Id FROM dbo.Anchor ORDER BY Id OFFSET @x ROWS FETCH NEXT 1 ROWS ONLY);", true)]
    [InlineData("IF @x > 0 BEGIN SET @x += 1; SET @x += 1; SET @x += 1; SET @x += 1; SET @x += 1; SET @x += 1; SET @x += 1; SET @x += 1; SET @x += 1; SET @x += 1; SET @x += 1; END RETURN @x;", false)]
    [InlineData("DECLARE @v INT = 0; IF @x > 0 BEGIN SET @v = 1; SET @v = 2; SET @v = 3; SET @v = 4; SET @v = 5; SET @v = 6; SET @v = 7; SET @v = 8; SET @v = 9; SET @v = 10; SET @v = 11; SET @v = 12; END RETURN @v;", true)]
    public async Task VariableTopAndOffset_MatchEngineInlineability(string body, bool inlineable)
    {
        var ddl = $"CREATE OR ALTER FUNCTION dbo.fn_ExtraProbe (@x INT) RETURNS INT AS BEGIN {body} END";
        await ExecuteAsync(ddl);
        var engineInlineable = await ScalarAsync<int>("SELECT CAST(is_inlineable AS INT) FROM sys.sql_modules WHERE object_id = OBJECT_ID('dbo.fn_ExtraProbe');");
        Assert.Equal(inlineable, engineInlineable == 1);

        var parsed = SqlScriptParser.ParseText("test.sql", Ddl + Environment.NewLine + ddl);
        Assert.False(parsed.HasErrors, string.Join("; ", parsed.Errors.Select(e => e.Message)));
        var catalog = CatalogBuilder.Build([parsed]);
        var predictedBlocker = catalog.TryGetScalarUdfInfo("dbo.fn_ExtraProbe", out var info) ? info!.InlineabilityBlocker : null;

        Assert.Equal(inlineable, predictedBlocker is null);
    }

    [Theory]
    [InlineData("RETURN CAST(ROWCOUNT_BIG() AS INT);", false)]
    [InlineData("RETURN CAST(ISNULL(SCOPE_IDENTITY(), 0) AS INT);", false)]
    [InlineData("RETURN DATEPART(HOUR, CAST('2024-01-01' AS DATETIME2) AT TIME ZONE 'UTC');", false)]
    [InlineData("DECLARE @v INT; SELECT @v = t.Doc.value('(/a)[1]', 'int') FROM dbo.XmlAnchor t WHERE t.Id = @x; RETURN @v;", false)]
    [InlineData("IF @x > 0 BEGIN SELECT @x = @x + 1; SELECT @x = @x + 1; SELECT @x = @x + 1; SELECT @x = @x + 1; SELECT @x = @x + 1; SELECT @x = @x + 1; SELECT @x = @x + 1; SELECT @x = @x + 1; SELECT @x = @x + 1; SELECT @x = @x + 1; SELECT @x = @x + 1; END RETURN @x;", false)]
    [InlineData("DECLARE @y INT = 0; IF @x > 0 BEGIN SET @x += 1; SET @x += 1; SET @x += 1; SET @x += 1; SET @x += 1; SET @x += 1; SET @x += 1; SET @x += 1; SET @x += 1; SET @x += 1; END IF @x > 1 BEGIN SET @y += 1; SET @y += 1; END RETURN @x + @y;", false)]
    [InlineData("IF @x > 0 BEGIN SET @x += 1; SET @x += 1; SET @x += 1; SET @x += 1; SET @x += 1; SET @x += 1; SET @x += 1; SET @x += 1; SET @x += 1; SET @x += 1; END ELSE BEGIN SET @x += 1; SET @x += 1; END RETURN @x;", false)]
    [InlineData("IF @x > 0 BEGIN SET @x += 1; SET @x += 1; SET @x += 1; SET @x += 1; SET @x += 1; SET @x += 1; END IF @x > 1 BEGIN SET @x += 1; SET @x += 1; SET @x += 1; SET @x += 1; SET @x += 1; END RETURN @x;", true)]
    public async Task AdditionalInlineabilityCases_MatchEngineAndScannerExact(string body, bool inlineable)
    {
        const string extraDdl = "IF OBJECT_ID('dbo.XmlAnchor') IS NULL CREATE TABLE dbo.XmlAnchor (Id INT NOT NULL, Doc XML NOT NULL);";
        await ExecuteAsync(extraDdl);
        var ddl = $"CREATE OR ALTER FUNCTION dbo.fn_ExactProbe (@x INT) RETURNS INT AS BEGIN {body} END";
        await ExecuteAsync(ddl);
        var engineInlineable = await ScalarAsync<int>("SELECT CAST(is_inlineable AS INT) FROM sys.sql_modules WHERE object_id = OBJECT_ID('dbo.fn_ExactProbe');");
        Assert.Equal(inlineable, engineInlineable == 1);

        var parsed = SqlScriptParser.ParseText("test.sql", Ddl + "\nGO\n" + extraDdl + "\nGO\n" + ddl);
        Assert.False(parsed.HasErrors, string.Join("; ", parsed.Errors.Select(e => e.Message)));
        var catalog = CatalogBuilder.Build([parsed]);
        var predictedBlocker = catalog.TryGetScalarUdfInfo("dbo.fn_ExactProbe", out var info) ? info!.InlineabilityBlocker : null;

        Assert.Equal(inlineable, predictedBlocker is null);
    }

    [Fact]
    public async Task CallerBeforeNonInlineableCalleeAndNonDeterministicUdfs_AreNotInlineableOrFolded()
    {
        await ExecuteAsync("DROP FUNCTION IF EXISTS dbo.fn_NonInlineCaller; DROP FUNCTION IF EXISTS dbo.fn_NonInlineCallee;");
        await ExecuteAsync("CREATE FUNCTION dbo.fn_NonInlineCallee (@x INT) RETURNS INT WITH SCHEMABINDING AS BEGIN RETURN CAST(ROWCOUNT_BIG() AS INT) + @x; END;");
        await ExecuteAsync("CREATE FUNCTION dbo.fn_NonInlineCaller (@x INT) RETURNS INT AS BEGIN RETURN dbo.fn_NonInlineCallee(@x); END;");

        var calleeEngineInlineable = await ScalarAsync<int>("SELECT CAST(is_inlineable AS INT) FROM sys.sql_modules WHERE object_id = OBJECT_ID('dbo.fn_NonInlineCallee');");
        Assert.Equal(0, calleeEngineInlineable);
        var callerPlan = await CaptureActualPlanAsync("SELECT dbo.fn_NonInlineCaller(Id) FROM dbo.Anchor;");
        Assert.Contains("UserDefinedFunction", callerPlan, StringComparison.Ordinal);

        var callerFirstSql = """
            CREATE FUNCTION dbo.fn_NonInlineCaller (@x INT)
            RETURNS INT
            AS
            BEGIN
                RETURN dbo.fn_NonInlineCallee(@x);
            END;
            GO
            CREATE FUNCTION dbo.fn_NonInlineCallee (@x INT)
            RETURNS INT
            WITH SCHEMABINDING
            AS
            BEGIN
                RETURN CAST(ROWCOUNT_BIG() AS INT) + @x;
            END;
            """;
        var parsed = SqlScriptParser.ParseText("caller_first.sql", callerFirstSql);
        var catalog = CatalogBuilder.Build([parsed]);

        Assert.True(catalog.TryGetScalarUdfInfo("dbo.fn_NonInlineCaller", out var callerInfo));
        Assert.NotNull(callerInfo!.InlineabilityBlocker);
        Assert.True(catalog.TryGetScalarUdfInfo("dbo.fn_NonInlineCallee", out var calleeInfo));
        Assert.NotNull(calleeInfo!.InlineabilityBlocker);
        Assert.True(Core.Rules.ScalarUdfClassifier.CannotBeFoldedToOneEvaluation(calleeInfo));
    }
}
