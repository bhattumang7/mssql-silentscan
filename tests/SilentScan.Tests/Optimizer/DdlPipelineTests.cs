using SilentScan.Core.Catalog;
using SilentScan.Core.Optimizer.Ir;
using SilentScan.Core.Parsing;
using Microsoft.SqlServer.TransactSql.ScriptDom;
using SilentScan.Core.Predicates;

namespace SilentScan.Tests.Optimizer;

public sealed class DdlPipelineTests
{
    private const string CreationStep = "TableCreationExecution is not ported.";

    private const string ExecutionStep = "IndexCreationExecution is not ported.";

    private const string PartitionScript =
        "CREATE PARTITION FUNCTION pf(int) AS RANGE LEFT FOR VALUES (1); CREATE PARTITION SCHEME ps AS PARTITION pf ALL TO ([PRIMARY]);";

    private static BoundPipelineRecord Run(string sql)
    {
        var parsed = new[] { SqlScriptParser.ParseText("ddl.sql", sql) };
        var shadow = new BoundPipelineShadow();
        var catalog = CatalogBuilder.Build(parsed);
        catalog.IsLedgerOn = false;
        shadow.Run(parsed, catalog);
        return Assert.Single(shadow.Records);
    }

    private static void Raises(string sql, string number)
    {
        var record = Run(sql);
        Assert.Equal((BoundPipelineOutcome.Error, number), (record.Outcome, record.Detail));
    }

    private static void StopsAt(string sql, string step)
    {
        var record = Run(sql);
        Assert.Equal((BoundPipelineOutcome.Unsupported, step), (record.Outcome, record.Detail));
    }

    [Theory]
    [InlineData("CREATE TABLE t(a int PRIMARY KEY, b int PRIMARY KEY);", "8110")]
    [InlineData("CREATE TABLE t(a int NOT NULL, b int NOT NULL, PRIMARY KEY (a), PRIMARY KEY (b));", "8110")]
    [InlineData("CREATE TABLE t(a int PRIMARY KEY CLUSTERED, b int UNIQUE CLUSTERED);", "8112")]
    [InlineData("CREATE TABLE t(a int NULL NOT NULL);", "8150")]
    [InlineData("CREATE TABLE t(a int CONSTRAINT c CHECK (a > 0), b int CONSTRAINT c CHECK (b > 0));", "8168")]
    [InlineData("CREATE TABLE t(a int, b int, INDEX i (a), INDEX i (b));", "8168")]
    [InlineData("CREATE TABLE t(a int CONSTRAINT [#c] UNIQUE);", "8166")]
    [InlineData("CREATE TABLE t(a int CHECK (a > 0) CHECK (a < 9));", "8148")]
    [InlineData("CREATE TABLE t(a int PRIMARY KEY UNIQUE);", "8151")]
    [InlineData("CREATE TABLE t(a int UNIQUE INDEX i);", "10793")]
    [InlineData("CREATE TABLE t(a int, b int, FOREIGN KEY (a, a) REFERENCES r (x, y));", "8136")]
    [InlineData("CREATE TABLE t(a int, b int, FOREIGN KEY (a, b) REFERENCES r (x));", "8139")]
    [InlineData("CREATE TABLE t(a int REFERENCES r (x, y));", "8140")]
    [InlineData("CREATE TABLE t(a int NULL IDENTITY);", "8147")]
    [InlineData("CREATE TABLE t(a uniqueidentifier ROWGUIDCOL, b uniqueidentifier ROWGUIDCOL);", "8196")]
    [InlineData("CREATE TABLE t(a varchar(9000));", "131")]
    [InlineData("CREATE TABLE t(a varchar(0));", "1001")]
    [InlineData("CREATE TABLE t(a datetime2(8));", "1002")]
    [InlineData("CREATE TABLE t(a decimal(5, 6));", "183")]
    [InlineData("CREATE TABLE t(a decimal(9000, 0));", "131")]
    [InlineData("CREATE TABLE t(a decimal(0, 0));", "1001")]
    [InlineData("CREATE TABLE t(a vector(2000));", "2717")]
    public void CreateTableRaisesTheEngineError(string sql, string number) => Raises(sql, number);

    [Theory]
    [InlineData("CREATE TABLE t(a int NOT NULL PRIMARY KEY, b int NULL UNIQUE, c int IDENTITY NOT NULL);")]
    [InlineData("CREATE TABLE t(a int PRIMARY KEY NONCLUSTERED, b int UNIQUE CLUSTERED, CHECK (a > 0), CHECK (a < 9));")]
    [InlineData("CREATE TABLE #t(a int CONSTRAINT c DEFAULT 1, b int CONSTRAINT d DEFAULT 2, INDEX i (a));")]
    public void KeyedCreateTableStopsAtExecution(string sql) => StopsAt(sql, CreationStep);

    [Theory]
    [InlineData("CREATE TABLE t(a int REFERENCES r (x), b int, c int, FOREIGN KEY (b, c) REFERENCES r (x, y));")]
    [InlineData("CREATE TABLE t(a varchar(max), b decimal(38, 38), c time(7), d char(8000), e nvarchar(4000), f float(53), g sql_variant, h text);")]
    [InlineData("CREATE TABLE t(a int IDENTITY(1, 1), b uniqueidentifier ROWGUIDCOL, c rowversion);")]
    [InlineData("CREATE TABLE t(a tinyint IDENTITY(255, 1));")]
    [InlineData("CREATE TABLE t(a smallint IDENTITY(-32768, -1));")]
    [InlineData("CREATE TABLE t(a decimal(3, 0) IDENTITY(-999, 999));")]
    public void CreateTableWithoutAnErrorStopsAtExecution(string sql) => StopsAt(sql, CreationStep);

    [Fact]
    public void ForeignKeyOnATemporaryTableIsPrintedAndSkipped() =>
        StopsAt("CREATE TABLE #t(a int REFERENCES r (x), b int CHECK (b > 0));", $"{CreationStep} (after errors 1756)");

    [Theory]
    [InlineData("CREATE TABLE t(a int, A int);", "2705")]
    [InlineData("CREATE TABLE t(a varchar(10) IDENTITY);", "2749")]
    [InlineData("CREATE TABLE t(a decimal(5, 2) IDENTITY);", "2749")]
    [InlineData("CREATE TABLE t(a int IDENTITY, b int IDENTITY);", "2744")]
    [InlineData("CREATE TABLE t(a int IDENTITY(1, 0));", "2753")]
    [InlineData("CREATE TABLE t(a tinyint IDENTITY(256, 1));", "2752")]
    [InlineData("CREATE TABLE t(a tinyint IDENTITY(1, -1));", "2753")]
    [InlineData("CREATE TABLE t(a decimal(3, 0) IDENTITY(1000, 1));", "2752")]
    [InlineData("CREATE TABLE t(a int ROWGUIDCOL);", "2761")]
    [InlineData("CREATE TABLE t(a rowversion, b timestamp);", "2738")]
    public void ColumnCompilationRaisesTheEngineError(string sql, string number) => Raises(sql, number);

    [Theory]
    [InlineData("CREATE TABLE t(a int NULL PRIMARY KEY);", "8111")]
    [InlineData("CREATE TABLE t(a int NULL, PRIMARY KEY (a));", "8111")]
    [InlineData("CREATE TABLE t(a int, PRIMARY KEY (zz));", "1911")]
    [InlineData("CREATE TABLE t(a int, INDEX i (zz));", "1911")]
    [InlineData("CREATE TABLE t(a varchar(max) PRIMARY KEY);", "1919")]
    [InlineData("CREATE TABLE t(a xml UNIQUE);", "1919")]
    [InlineData("CREATE TABLE t(a geometry, INDEX i (a));", "1919")]
    [InlineData("CREATE TABLE t(a int, b text, UNIQUE (b));", "1919")]
    [InlineData("CREATE TABLE t(a int, b int, PRIMARY KEY (a, A));", "1909")]
    [InlineData("CREATE TABLE t(a int, b AS a + 1 PRIMARY KEY);", "1711")]
    [InlineData("CREATE TABLE t(a int, b AS a, c AS b + 1);", "1759")]
    [InlineData("CREATE TABLE t(a int, b AS zz);", "207")]
    [InlineData("CREATE TABLE t(a int, b AS b);", "1759")]
    [InlineData("CREATE TABLE t(a int, b AS c, c AS 1);", "1759")]
    [InlineData("CREATE TABLE t(a int, a AS 1);", "2705")]
    [InlineData("CREATE TABLE t(a int) TEXTIMAGE_ON [PRIMARY];", "1709")]
    [InlineData("CREATE TABLE t(a sysname(10));", "2716")]
    [InlineData("CREATE TABLE t(a AS 1);", "102")]
    [InlineData("CREATE TABLE t(a AS 1, a AS 2);", "102")]
    [InlineData("CREATE TABLE t(a nvarchar(4001));", "2717")]
    [InlineData("CREATE TABLE t(a nchar(5000));", "2717")]
    [InlineData("CREATE TABLE t(a decimal(39, 2));", "2750")]
    [InlineData("CREATE TABLE t(a float(54));", "2750")]
    [InlineData("CREATE TABLE t(a int COLLATE Latin1_General_CI_AS);", "447")]
    [InlineData("CREATE TABLE t(a int, b AS SUM(a));", "175")]
    [InlineData("CREATE TABLE t(a int) FILESTREAM_ON [PRIMARY];", "1716")]
    [InlineData("CREATE TABLE t(a int, INDEX i (a) WITH (IGNORE_DUP_KEY = ON));", "1916")]
    [InlineData("CREATE TABLE t(a int, b AS GETDATE() PERSISTED);", "4936")]
    [InlineData("CREATE TABLE t(a int, b AS RAND() PERSISTED);", "4936")]
    [InlineData("CREATE TABLE t(a int, b AS DATEPART(weekday, GETDATE()) PERSISTED);", "4936")]
    [InlineData("CREATE TABLE t(a datetime, b AS DATEPART(weekday, a) PERSISTED);", "4936")]
    [InlineData("CREATE TABLE t(a varchar(30), b AS CAST(a AS datetime) PERSISTED);", "4936")]
    [InlineData("CREATE TABLE t(a varchar(30), b AS CONVERT(datetime, a, 100) PERSISTED);", "4936")]
    [InlineData("CREATE TABLE t(a datetime, b AS CONVERT(varchar(30), a) PERSISTED);", "4936")]
    [InlineData("CREATE TABLE t(a datetime, b AS DATEDIFF(day, '20000101', a) PERSISTED);", "4936")]
    [InlineData("CREATE TABLE t(a sql_variant, b AS CAST(a AS int) PERSISTED);", "4936")]
    [InlineData("CREATE TABLE t(a date, b AS CAST(a AS varchar(30)) PERSISTED);", "4936")]
    [InlineData("CREATE TABLE t(a varchar(30), b AS CONVERT(date, a, 23) PERSISTED);", "4936")]
    [InlineData("SET QUOTED_IDENTIFIER OFF; CREATE TABLE t(a int, b AS a PERSISTED);", "1934")]
    [InlineData("SET QUOTED_IDENTIFIER OFF; CREATE TABLE t(a int, b AS GETDATE() PERSISTED);", "1934")]
    [InlineData("SET NUMERIC_ROUNDABORT ON; CREATE TABLE t(a int, b AS a PERSISTED);", "1934")]
    [InlineData("SET ANSI_WARNINGS OFF; CREATE TABLE t(a int, b AS a UNIQUE);", "1934")]
    [InlineData("SET ANSI_NULLS OFF; CREATE TABLE t(a int, b AS a UNIQUE);", "1935")]
    [InlineData("CREATE TABLE t(a int, b AS GETDATE() UNIQUE);", "2729")]
    [InlineData("CREATE TABLE t(a int, b AS GETDATE(), INDEX i (b));", "2729")]
    [InlineData("CREATE TABLE t(a float, b AS a * 2 UNIQUE);", "2799")]
    public void KeyComputedAndTypeErrorsAreRaised(string sql, string number) => Raises(sql, number);

    [Theory]
    [InlineData("CREATE TABLE t(a int, INDEX i (a) WITH (SORT_IN_TEMPDB = ON));", "155")]
    [InlineData("CREATE TABLE t(a int, INDEX i (a) WITH (ONLINE = ON));", "155")]
    [InlineData("CREATE TABLE t(a int, INDEX i (a) WITH (ONLINE = OFF));", "155")]
    [InlineData("CREATE TABLE t(a int, INDEX i (a) WITH (MAXDOP = 1));", "155")]
    [InlineData("CREATE TABLE t(a int, INDEX i (a) WITH (DROP_EXISTING = OFF));", "155")]
    [InlineData("CREATE TABLE t(a int PRIMARY KEY WITH (COMPRESS_ALL_ROW_GROUPS = ON));", "155")]
    [InlineData("CREATE TABLE t(a int PRIMARY KEY WITH (OPTIMIZE_FOR_ARRAY_SEARCH = ON));", "155")]
    [InlineData("CREATE TABLE t(a int, a int, INDEX i (a) WITH (MAXDOP = 1));", "155")]
    [InlineData("CREATE TABLE t(a int PRIMARY KEY WITH (BUCKET_COUNT = 8));", "10790")]
    [InlineData("CREATE TABLE t(a int, INDEX i (a) WITH (BUCKET_COUNT = 8));", "10790")]
    [InlineData("CREATE TABLE t(a int, INDEX i NONCLUSTERED HASH (a) WITH (BUCKET_COUNT = 0));", "41303")]
    [InlineData("CREATE TABLE t(a int, INDEX i NONCLUSTERED HASH (a) WITH (BUCKET_COUNT = 2000000000));", "41303")]
    [InlineData("CREATE TABLE t(a int, INDEX i CLUSTERED COLUMNSTORE WITH (FILLFACTOR = 50));", "35317")]
    [InlineData("CREATE TABLE t(a int, INDEX i NONCLUSTERED COLUMNSTORE (a) WITH (SORT_IN_TEMPDB = ON));", "35317")]
    [InlineData("CREATE TABLE t(a int, INDEX i CLUSTERED COLUMNSTORE WITH (ALLOW_ROW_LOCKS = ON));", "35318")]
    [InlineData("CREATE TABLE t(a int, INDEX i CLUSTERED COLUMNSTORE WITH (XML_COMPRESSION = ON));", "16210")]
    [InlineData("CREATE TABLE t(a int, INDEX i CLUSTERED COLUMNSTORE WITH (MAXDOP = 1));", "155")]
    [InlineData("CREATE TABLE t(a int, INDEX i CLUSTERED COLUMNSTORE WITH (DATA_COMPRESSION = PAGE));", "10799")]
    [InlineData("CREATE TABLE t(a int PRIMARY KEY WITH (STATISTICS_INCREMENTAL = ON));", "9108")]
    [InlineData("CREATE TABLE t(a int PRIMARY KEY WITH (DATA_COMPRESSION = PAGE ON PARTITIONS (1)));", "7729")]
    [InlineData("CREATE TABLE t(a int, INDEX i (a) WITH (XML_COMPRESSION = ON ON PARTITIONS (1)));", "7729")]
    [InlineData("CREATE TABLE t(a int, INDEX i (a) WITH (RESUMABLE = ON));", "11438")]
    [InlineData("CREATE TABLE t(a xml, INDEX i CLUSTERED COLUMNSTORE);", "35343")]
    [InlineData("CREATE TABLE t(a sql_variant, INDEX i NONCLUSTERED COLUMNSTORE (a));", "35343")]
    [InlineData("CREATE TABLE t(a varchar(max), INDEX i NONCLUSTERED COLUMNSTORE (a));", "1919")]
    [InlineData("CREATE TABLE t(a int, INDEX i NONCLUSTERED HASH (a DESC) WITH (BUCKET_COUNT = 10));", "10794")]
    [InlineData("CREATE TABLE t(a int, INDEX i NONCLUSTERED HASH (a ASC) WITH (BUCKET_COUNT = 10));", "10794")]
    [InlineData("CREATE TABLE t(a int, PRIMARY KEY NONCLUSTERED HASH (a DESC) WITH (BUCKET_COUNT = 10));", "10794")]
    [InlineData("CREATE TABLE t(a int, b AS a + 1 PERSISTED, INDEX i CLUSTERED COLUMNSTORE);", "35307")]
    [InlineData("CREATE TABLE t(a int, b AS a + 1, INDEX i NONCLUSTERED COLUMNSTORE (b));", "35307")]
    [InlineData("CREATE TABLE t(a int, b AS a + 1 PERSISTED, INDEX i NONCLUSTERED COLUMNSTORE (b));", "35307")]
    [InlineData("CREATE TABLE t(a hierarchyid, INDEX i CLUSTERED COLUMNSTORE);", "35343")]
    [InlineData("CREATE TABLE t(a sql_variant PRIMARY KEY, b int, INDEX i NONCLUSTERED COLUMNSTORE (b));", "35343")]
    [InlineData("CREATE TABLE t(a int, b int, INDEX i NONCLUSTERED COLUMNSTORE (a), INDEX j NONCLUSTERED COLUMNSTORE (b));", "35339")]
    [InlineData("CREATE TABLE t(a int, INDEX c CLUSTERED COLUMNSTORE, INDEX j NONCLUSTERED COLUMNSTORE (a));", "35339")]
    [InlineData("CREATE TABLE t(a int, INDEX i NONCLUSTERED HASH (a) WITH (BUCKET_COUNT = 16));", "10791")]
    [InlineData("CREATE TABLE t(a int PRIMARY KEY NONCLUSTERED HASH WITH (BUCKET_COUNT = 16));", "10791")]
    [InlineData("CREATE TABLE t(a int, INDEX i UNIQUE CLUSTERED COLUMNSTORE);", "35301")]
    [InlineData("CREATE TABLE t(a int, INDEX i NONCLUSTERED COLUMNSTORE (a DESC));", "35302")]
    [InlineData("CREATE TABLE t(a int, INDEX i NONCLUSTERED COLUMNSTORE (a) INCLUDE (a));", "35311")]
    [InlineData("CREATE TABLE t(a int, b int, INDEX i CLUSTERED (a) INCLUDE (b));", "10601")]
    [InlineData("CREATE TABLE t(a int, INDEX i NONCLUSTERED HASH (a));", "10789")]
    [InlineData("CREATE TABLE t(a int PRIMARY KEY NONCLUSTERED HASH);", "10789")]
    [InlineData("CREATE TABLE t(a int, INDEX i (a) WITH (MAX_DURATION = 0));", "11432")]
    [InlineData("CREATE TABLE t(a int, INDEX i (a) WITH (MAX_DURATION = 10081));", "11432")]
    [InlineData("CREATE TABLE t(a int, INDEX i (a) WITH (MAX_DURATION = 1));", "11431")]
    [InlineData("CREATE TABLE t(a int, INDEX i (a) WITH (MAX_DURATION = 1, RESUMABLE = ON));", "11438")]
    [InlineData("CREATE TABLE t(a int, INDEX i (a) WITH (MAX_DURATION = 1, RESUMABLE = OFF));", "11431")]
    public void IndexOptionsRaiseTheEngineError(string sql, string number) => Raises(sql, number);

    [Theory]
    [InlineData("CREATE TABLE t(a int PRIMARY KEY WITH (DATA_COMPRESSION = PAGE));")]
    [InlineData("CREATE TABLE t(a int, INDEX i (a) WITH (DATA_COMPRESSION = ROW));")]
    [InlineData("CREATE TABLE t(a int UNIQUE WITH (DATA_COMPRESSION = NONE, XML_COMPRESSION = ON));")]
    [InlineData("CREATE TABLE t(a int PRIMARY KEY WITH (STATISTICS_INCREMENTAL = OFF));")]
    [InlineData("CREATE TABLE t(a int PRIMARY KEY WITH (IGNORE_DUP_KEY = ON (SUPPRESS_MESSAGES = ON)));")]
    [InlineData("CREATE TABLE t(a int, PRIMARY KEY (a) WITH SORTED_DATA);")]
    [InlineData("CREATE TABLE t(a int PRIMARY KEY ON [DEFAULT]) ON [DEFAULT];")]
    [InlineData("CREATE TABLE t(a int, INDEX i (a) WITH (RESUMABLE = OFF));")]
    public void AcceptedIndexOptionsStopAtExecution(string sql) => StopsAt(sql, CreationStep);

    [Theory]
    [InlineData("CREATE TABLE t(a int, INDEX i CLUSTERED COLUMNSTORE);")]
    [InlineData("CREATE TABLE t(a int, b varchar(10), INDEX i NONCLUSTERED COLUMNSTORE (b, a));")]
    [InlineData("CREATE TABLE t(a uniqueidentifier, b decimal(38, 0), c datetimeoffset(7), d varchar(max), INDEX i CLUSTERED COLUMNSTORE);")]
    [InlineData("CREATE TABLE t(a int, b int, INDEX c CLUSTERED COLUMNSTORE, INDEX i (b));")]
    [InlineData("CREATE TABLE t(a int PRIMARY KEY NONCLUSTERED, INDEX c CLUSTERED COLUMNSTORE);")]
    [InlineData("CREATE TABLE t(a int, b AS a + 1, INDEX i CLUSTERED COLUMNSTORE);")]
    [InlineData("CREATE TABLE t(a int PRIMARY KEY, INDEX c CLUSTERED COLUMNSTORE);")]
    [InlineData("CREATE TABLE t(a int PRIMARY KEY, b int, INDEX i CLUSTERED (b));")]
    [InlineData("CREATE TABLE t(a int PRIMARY KEY, b int UNIQUE CLUSTERED);")]
    [InlineData("CREATE TABLE t(a xml, b int, INDEX i NONCLUSTERED COLUMNSTORE (b));")]
    public void ColumnstoreIndexesStopAtExecution(string sql) => StopsAt(sql, CreationStep);

    [Theory]
    [InlineData("CREATE TABLE t(a int, INDEX i CLUSTERED COLUMNSTORE WITH (ONLINE = ON));", "ColumnstoreOnlineIndexFeatureSwitch is not ported.")]
    [InlineData("CREATE TABLE t(a int PRIMARY KEY ON ps(a));", "UnknownDataSpace is not ported.")]
    [InlineData("CREATE TABLE t(a int, INDEX i (a) ON ps(a));", "UnknownDataSpace is not ported.")]
    [InlineData("CREATE TABLE t(a int) ON myfg;", "UnknownDataSpace is not ported.")]
    [InlineData("CREATE TABLE t(a int PRIMARY KEY ON myfg);", "UnknownDataSpace is not ported.")]
    [InlineData("CREATE TABLE t(a int, INDEX i (a) ON myfg);", "UnknownDataSpace is not ported.")]
    [InlineData("CREATE TABLE t(a int PRIMARY KEY WITH (DATA_COMPRESSION = PAGE ON PARTITIONS (1)), b int UNIQUE WITH (STATISTICS_INCREMENTAL = ON));", "PartitionOptionErrorOrder is not ported.")]
    public void UnresolvedIndexClausesNameTheirStep(string sql, string step) => StopsAt(sql, step);

    [Fact]
    public void OptionsTheParserCannotWriteOnARowstoreIndexRaiseTheEngineError()
    {
        AssertOptionError(122, new CompressionDelayIndexOption { OptionKind = IndexOptionKind.CompressionDelay });
        AssertOptionError(
            122,
            new IgnoreDupKeyIndexOption { OptionKind = IndexOptionKind.IgnoreDupKey, OptionState = OptionState.Off, SuppressMessagesOption = true });
        AssertOptionError(
            10798,
            new DataCompressionOption { OptionKind = IndexOptionKind.DataCompression, CompressionLevel = DataCompressionLevel.ColumnStore });
    }

    private static void AssertOptionError(int number, IndexOption option)
    {
        var binder = new DdlStatementBinder(
            new BindSession { Settings = new BindSettings { LedgerDatabase = false } },
            StringComparer.OrdinalIgnoreCase);
        var raised = Assert.Throws<EngineErrorException>(() => new IndexOptionCheck(binder).Check([option], null, string.Empty));
        Assert.Equal(number, raised.Number);
    }

    [Theory]
    [InlineData("t(a int) ON ps(a);", "TableCreationExecution is not ported.")]
    [InlineData("t(a int, b int, PRIMARY KEY (a, b)) ON ps(b);", "TableCreationExecution is not ported.")]
    [InlineData("t(a int UNIQUE ON [PRIMARY], b int) ON ps(b);", "TableCreationExecution is not ported.")]
    [InlineData("t(a int, b varchar(max)) ON ps(a) TEXTIMAGE_ON [PRIMARY];", "1707")]
    [InlineData("t(a int, b varchar(max)) TEXTIMAGE_ON [default];", "TableCreationExecution is not ported.")]
    [InlineData("t(a int) ON ps(b);", "1911")]
    [InlineData("t(a int) ON [PRIMARY](a);", "2704")]
    [InlineData("t(a int) ON ps;", "2726")]
    [InlineData("t(a int, b int) ON ps(a, b);", "2726")]
    [InlineData("t(a int, b AS a + 1) ON ps(b);", "7724")]
    [InlineData("t(a bigint) ON ps(a);", "7726")]
    [InlineData("t(a int PRIMARY KEY, b int) ON ps(b);", "1908")]
    [InlineData("t(a int, b int, INDEX i UNIQUE (a)) ON ps(b);", "1908")]
    public void PartitionedTablesFollowTheDeclaredScheme(string table, string detail) =>
        Assert.Equal(detail, Last($"{PartitionScript} CREATE TABLE {table}").Detail);

    [Fact]
    public void APartitionColumnWithAnotherCollationIsRejected() =>
        Assert.Equal(
            "7727",
            Last("CREATE PARTITION FUNCTION cf(varchar(10) COLLATE Latin1_General_BIN2) AS RANGE LEFT FOR VALUES ('a'); CREATE PARTITION SCHEME cs AS PARTITION cf ALL TO ([PRIMARY]); CREATE TABLE t(a varchar(10)) ON cs(a);").Detail);

    [Fact]
    public void AnUnknownDataSpaceIsRejectedWhenTheCatalogListsThemAll()
    {
        var parsed = new[] { SqlScriptParser.ParseText("ddl.sql", "CREATE TABLE t(a int) ON myfg;") };
        var shadow = new BoundPipelineShadow();
        var catalog = CatalogBuilder.Build(parsed);
        catalog.IsLedgerOn = false;
        catalog.DataSpaces.Complete = true;
        shadow.Run(parsed, catalog);
        Assert.Equal("1921", Assert.Single(shadow.Records).Detail);
    }

    private static BoundPipelineRecord Last(string sql)
    {
        var parsed = new[] { SqlScriptParser.ParseText("ddl.sql", sql) };
        var shadow = new BoundPipelineShadow();
        var catalog = CatalogBuilder.Build(parsed);
        catalog.IsLedgerOn = false;
        shadow.Run(parsed, catalog);
        return shadow.Records[^1];
    }

    [Fact]
    public void KeyColumnLimitAppliesToATableConstraint()
    {
        var names = Enumerable.Range(0, 33).Select(i => $"c{i}").ToList();
        Raises(
            $"CREATE TABLE t({string.Join(", ", names.Select(name => $"{name} int NOT NULL"))}, PRIMARY KEY ({string.Join(", ", names)}));",
            "1904");
    }

    [Theory]
    [InlineData("CREATE TABLE t(a int PRIMARY KEY, b int UNIQUE, c int, INDEX i (c, b));")]
    [InlineData("CREATE TABLE t(a int, b AS a + 1 PERSISTED PRIMARY KEY);")]
    [InlineData("CREATE TABLE t(a int, b AS ISNULL(a, 0) PRIMARY KEY);")]
    [InlineData("CREATE TABLE t(a int, b AS a UNIQUE);")]
    [InlineData("CREATE TABLE t(a int, b AS a PERSISTED NOT NULL);")]
    [InlineData("CREATE TABLE t(a int, b AS CAST(a AS bigint) PERSISTED);")]
    [InlineData("CREATE TABLE t(a float, b AS a * 2 PERSISTED UNIQUE);")]
    [InlineData("CREATE TABLE t(a datetime, b AS CONVERT(varchar(30), a, 112) PERSISTED);")]
    [InlineData("CREATE TABLE t(a int, b AS GETDATE());")]
    [InlineData("SET QUOTED_IDENTIFIER OFF; CREATE TABLE t(a int, b AS a);")]
    [InlineData("SET ARITHABORT OFF; CREATE TABLE t(a int, b AS a PERSISTED);")]
    [InlineData("SET QUOTED_IDENTIFIER OFF; SET QUOTED_IDENTIFIER ON; CREATE TABLE t(a int, b AS a PERSISTED);")]
    [InlineData("CREATE TABLE t(a int, b AS RAND(1) PERSISTED);")]
    [InlineData("CREATE TABLE t(a int PRIMARY KEY WITH (PAD_INDEX = OFF, STATISTICS_NORECOMPUTE = OFF, IGNORE_DUP_KEY = OFF, ALLOW_ROW_LOCKS = ON, ALLOW_PAGE_LOCKS = ON, FILLFACTOR = 90) ON [PRIMARY]) ON [PRIMARY];")]
    [InlineData("CREATE TABLE t(a nvarchar(max), b xml, c sysname, d hierarchyid PRIMARY KEY) TEXTIMAGE_ON [PRIMARY];")]
    public void KeysAndComputedColumnsStopAtExecution(string sql) => StopsAt(sql, CreationStep);

    [Fact]
    public void CompiledColumnsAreKeptInTheTableState()
    {
        var state = CompileColumns("CREATE TABLE t(a int IDENTITY NOT FOR REPLICATION, b int NULL, c varchar(max), d AS b PERSISTED, e rowversion NOT NULL);");

        Assert.Equal("a,b,c,e,d", string.Join(",", state.Columns.Select(column => column.Name)));
        Assert.Equal("1,2,3,5,4", string.Join(",", state.Columns.Select(column => column.ColumnId)));
        var identity = state.Columns[0];
        Assert.True(identity.Identity && identity.NotForReplication && identity.NotNullable);
        Assert.True(state.Columns[1].DeclaredNull);
        Assert.False(state.Columns[1].NotNullable);
        Assert.True(state.Columns[4].Computed && state.Columns[4].Persisted);
        Assert.Equal(
            TableDefinitionFacts.Identity | TableDefinitionFacts.LargeObject | TableDefinitionFacts.Timestamp,
            state.Facts);
        Assert.Equal(0xa, state.PlanState);
    }

    [Theory]
    [InlineData("CREATE TABLE t(a int IDENTITY);", 0xe)]
    [InlineData("CREATE TABLE t(a rowversion NOT NULL);", 0xf)]
    [InlineData("CREATE TABLE t(a rowversion);", 0xf)]
    [InlineData("CREATE TABLE t(a int);", null)]
    public void PlanStateFollowsTheColumns(string sql, int? expected) => Assert.Equal(expected, CompileColumns(sql).PlanState);

    private static TableDefineState CompileColumns(string sql)
    {
        var settings = new BindSettings { LedgerDatabase = false };
        var binder = new DdlStatementBinder(new BindSession { Settings = settings }, StringComparer.OrdinalIgnoreCase) { AnsiNullDefaultOn = true };
        var script = (TSqlScript)SqlScriptParser.ParseText("ddl.sql", sql).Fragment!;
        var statement = (CreateTableStatement)script.Batches[0].Statements[0];
        var state = new TableDefineState { TableName = "t" };
        var errors = new TableDefineErrors(binder, _ => false, state);
        new TableDefineColumnCompilation(binder, settings, StringComparer.OrdinalIgnoreCase, state, errors)
            .Compile(statement.Definition.ColumnDefinitions, hasTextImageClause: false);
        return state;
    }

    [Theory]
    [InlineData(1024, null)]
    [InlineData(1025, "1702")]
    public void CreateTableColumnCountIsLimited(int count, string? number)
    {
        var sql = $"CREATE TABLE t({string.Join(", ", Enumerable.Range(0, count).Select(i => $"c{i} int"))});";
        if (number is null)
        {
            StopsAt(sql, CreationStep);
            return;
        }

        Raises(sql, number);
    }

    [Theory]
    [InlineData("CREATE TABLE t(a dbo.alias);", "ColumnTypeResolution is not ported.")]
    [InlineData("CREATE TABLE t(a AS 1, CHECK (a > 0));", "TableWithoutDataColumn is not ported.")]
    [InlineData("CREATE TABLE t(a int, b AS SUM(a) OVER ());", "ComputedColumnWindowFunction is not ported.")]
    [InlineData("CREATE TABLE t(a int, b AS dbo.f(a));", "ComputedColumnUserFunction is not ported.")]
    [InlineData("CREATE TABLE t(a int) ON scheme (a);", "UnknownDataSpace is not ported.")]
    [InlineData("CREATE TABLE t(a bigint IDENTITY(3000000000, 1));", "IdentityValueLoad is not ported.")]
    public void UnportedColumnFormsNameTheirStep(string sql, string step) => StopsAt(sql, step);

    [Theory]
    [InlineData("CREATE TABLE t(a int);", "LedgerTableDefaults is not ported.")]
    [InlineData("CREATE TABLE #t(a int);", "TableCreationExecution is not ported.")]
    public void LedgerDatabaseStopsPermanentTables(string sql, string step) => StopsWithLedger(sql, true, step);

    [Theory]
    [InlineData("CREATE TABLE t(a int);", "The setting LedgerDatabase has no known value.")]
    [InlineData("CREATE TABLE #t(a int);", "TableCreationExecution is not ported.")]
    public void UnknownLedgerStateStopsPermanentTables(string sql, string step) => StopsWithLedger(sql, null, step);

    private static void StopsWithLedger(string sql, bool? ledger, string step)
    {
        var session = new BindSession { Settings = new BindSettings { LedgerDatabase = ledger } };
        var binder = new DdlStatementBinder(session, StringComparer.OrdinalIgnoreCase);
        var script = (TSqlScript)SqlScriptParser.ParseText("ddl.sql", sql).Fragment!;
        var error = Assert.Throws<NotSupportedException>(() => binder.Bind(script.Batches[0].Statements[0]));
        Assert.Equal(step, error.Message);
    }

    [Theory]
    [InlineData(ConstraintKind.PrimaryKey, false, 8135)]
    [InlineData(ConstraintKind.Unique, false, 8135)]
    public void TableConstraintWithoutColumnsIsRejected(ConstraintKind kind, bool columnLevel, int number)
    {
        var definition = new TableDefinitionNode[]
        {
            new ColumnDefinitionNode("a", computed: false),
            new ConstraintDefinitionNode(kind) { ColumnLevel = columnLevel },
        };
        Assert.Equal(number, Assert.Throws<EngineErrorException>(() => Normalize(definition)).Number);
    }

    [Fact]
    public void ForeignKeyColumnLimitIsThirtyTwo()
    {
        static TableDefinitionNode[] Definition(int count) =>
        [
            new ConstraintDefinitionNode(ConstraintKind.ForeignKey)
            {
                ReferencingColumns = Columns(count),
                ReferencedColumns = Columns(count),
            },
        ];

        Normalize(Definition(32));
        Assert.Equal(8138, Assert.Throws<EngineErrorException>(() => Normalize(Definition(33))).Number);
    }

    [Theory]
    [InlineData(33, 0, 2728)]
    [InlineData(32, 0, 0)]
    [InlineData(0, 33, 35332)]
    [InlineData(0, 32, 0)]
    public void PartitionAndOrderListsAreLimited(int partition, int order, int number) =>
        Compiles(Shape(["a"], partition: Columns(partition), order: Columns(order)), new BindSettings(), number);

    [Fact]
    public void RepeatedOrderColumnIsRejected() =>
        Compiles(Shape(["a"], order: ["b", "B"]), new BindSettings(), 35331);

    [Theory]
    [InlineData(false, 1916)]
    [InlineData(true, 0)]
    public void IgnoreDuplicateKeyNeedsAUniqueIndex(bool unique, int number) =>
        Compiles(Shape(["a"], unique: unique, ignoreDuplicates: true), new BindSettings(), number);

    [Theory]
    [InlineData(17, false, 17, 0)]
    [InlineData(12, false, 17, 1904)]
    [InlineData(17, true, 17, 1904)]
    [InlineData(12, false, 16, 0)]
    public void KeyColumnLimitFollowsVersionAndTraceFlag(int version, bool traceFlag, int columns, int number)
    {
        var settings = new BindSettings
        {
            EngineMajorVersion = version,
            GlobalTraceFlags = traceFlag ? [3859] : [],
        };
        Compiles(Shape(Columns(columns)!), settings, number);
    }

    [Fact]
    public void ConfiguredElevationStopsTheIndexStatement()
    {
        var session = new BindSession { Settings = new BindSettings { IndexElevationConfigured = true } };
        var statement = SqlScriptParser.ParseText("ddl.sql", "CREATE INDEX i ON t (a);");
        var binder = new DdlStatementBinder(session, StringComparer.OrdinalIgnoreCase);
        var script = (TSqlScript)statement.Fragment;
        var error = Assert.Throws<NotSupportedException>(() => binder.Bind(script.Batches[0].Statements[0]));
        Assert.Equal("IndexElevation is not ported.", error.Message);
    }

    [Theory]
    [InlineData("CREATE TABLE t(a int NOT NULL, b int NULL);", "ALTER TABLE t ADD c int;")]
    [InlineData("CREATE TABLE t(a int NOT NULL, b int NULL);", "ALTER TABLE t ADD c int NOT NULL DEFAULT 1;")]
    [InlineData("CREATE TABLE t(a int NOT NULL, b int NULL);", "ALTER TABLE t ADD c AS a + 1;")]
    [InlineData("CREATE TABLE t(a int NOT NULL, b int NULL);", "ALTER TABLE t ADD c AS a + 1 PERSISTED;")]
    [InlineData("CREATE TABLE t(a int NOT NULL, b int NULL);", "ALTER TABLE t ADD c int IDENTITY(1, 1);")]
    [InlineData("CREATE TABLE t(a int NOT NULL, b int NULL);", "ALTER TABLE t ADD CONSTRAINT p PRIMARY KEY (a);")]
    [InlineData("CREATE TABLE t(a int NOT NULL, b int NULL);", "ALTER TABLE t ADD CONSTRAINT u UNIQUE (b);")]
    [InlineData("CREATE TABLE t(a int NOT NULL, b int NULL);", "ALTER TABLE t ADD CONSTRAINT k CHECK (a > 0);")]
    [InlineData("CREATE TABLE t(a int NOT NULL, b int NULL);", "ALTER TABLE t ADD CONSTRAINT d DEFAULT 5 FOR b;")]
    [InlineData("CREATE TABLE t(a int NOT NULL PRIMARY KEY, b int IDENTITY, c uniqueidentifier ROWGUIDCOL);", "ALTER TABLE t ADD d int NULL;")]
    [InlineData("CREATE TABLE t(a int, INDEX c CLUSTERED COLUMNSTORE);", "ALTER TABLE t ADD d int NULL;")]
    [InlineData("CREATE TABLE t(e int, v varchar(40), g uniqueidentifier);", "ALTER TABLE t ADD DEFAULT NEWSEQUENTIALID() FOR g;")]
    [InlineData("CREATE TABLE t(a int IDENTITY, b int NULL DEFAULT 1, e int, v varchar(40), g uniqueidentifier, x xml);", "ALTER TABLE t ADD DEFAULT (NEWSEQUENTIALID()) FOR g;")]
    public void AlterTableAddStopsAtExecution(string table, string sql) =>
        Assert.Equal("TableAlterExecution is not ported.", AlterOutcome(table, sql));

    [Theory]
    [InlineData("CREATE TABLE t(a int NOT NULL, b int NULL);", "ALTER TABLE t ADD a int;", "2705")]
    [InlineData("CREATE TABLE t(a int NOT NULL, b int NULL);", "ALTER TABLE t ADD A AS b + 1;", "2705")]
    [InlineData("CREATE TABLE t(a int NOT NULL, b int NULL);", "ALTER TABLE t ADD c int, c int;", "2705")]
    [InlineData("CREATE TABLE t(a int NOT NULL, b int NULL);", "ALTER TABLE t ADD CONSTRAINT p PRIMARY KEY (b);", "8111")]
    [InlineData("CREATE TABLE t(a int NOT NULL, b int NULL);", "ALTER TABLE t ADD CONSTRAINT u UNIQUE (zz);", "1911")]
    [InlineData("CREATE TABLE t(a int NOT NULL, b int NULL);", "ALTER TABLE t ADD c int PRIMARY KEY, d int PRIMARY KEY;", "8110")]
    [InlineData("CREATE TABLE t(a int NOT NULL PRIMARY KEY, b int IDENTITY, c uniqueidentifier ROWGUIDCOL);", "ALTER TABLE t ADD CONSTRAINT q PRIMARY KEY (a);", "1779")]
    [InlineData("CREATE TABLE t(a int NOT NULL PRIMARY KEY, b int IDENTITY, c uniqueidentifier ROWGUIDCOL);", "ALTER TABLE t ADD d int IDENTITY;", "2744")]
    [InlineData("CREATE TABLE t(a int NOT NULL PRIMARY KEY, b int IDENTITY, c uniqueidentifier ROWGUIDCOL);", "ALTER TABLE t ADD d uniqueidentifier ROWGUIDCOL;", "8196")]
    [InlineData("CREATE TABLE t(a int, INDEX c CLUSTERED COLUMNSTORE);", "ALTER TABLE t ADD d sql_variant;", "35343")]
    [InlineData("CREATE TABLE t(a int, INDEX c CLUSTERED COLUMNSTORE);", "ALTER TABLE t ADD d AS a + 1 PERSISTED;", "35307")]
    [InlineData("CREATE TABLE t(a int, INDEX c CLUSTERED COLUMNSTORE, INDEX i (a));", "ALTER TABLE t ADD d varchar(max);", "ColumnstoreLobTableFlag is not ported.")]
    [InlineData("CREATE TABLE t(a int IDENTITY, b int NULL DEFAULT 1, c rowversion, d AS b + 1, e int, f uniqueidentifier);", "ALTER TABLE t ADD CONSTRAINT x DEFAULT 5 FOR zz;", "1752")]
    [InlineData("CREATE TABLE t(a int IDENTITY, b int NULL DEFAULT 1, c rowversion, d AS b + 1, e int, f uniqueidentifier);", "ALTER TABLE t ADD DEFAULT 5 FOR d;", "1752")]
    [InlineData("CREATE TABLE t(a int IDENTITY, b int NULL DEFAULT 1, c rowversion, d AS b + 1, e int, f uniqueidentifier);", "ALTER TABLE t ADD DEFAULT 5 FOR c;", "1755")]
    [InlineData("CREATE TABLE t(a int IDENTITY, b int NULL DEFAULT 1, c rowversion, d AS b + 1, e int, f uniqueidentifier);", "ALTER TABLE t ADD DEFAULT 5 FOR a;", "1754")]
    [InlineData("CREATE TABLE t(a int IDENTITY, b int NULL DEFAULT 1, c rowversion, d AS b + 1, e int, f uniqueidentifier);", "ALTER TABLE t ADD DEFAULT 5 FOR b;", "1781")]
    [InlineData("CREATE TABLE t(a int IDENTITY, b int NULL DEFAULT 1, c rowversion, d AS b + 1, e int, f uniqueidentifier);", "ALTER TABLE t ADD DEFAULT 5 FOR e, DEFAULT 6 FOR E;", "1781")]
    [InlineData("CREATE TABLE t(a int IDENTITY, b int NULL DEFAULT 1, c rowversion, d AS b + 1, e int, f uniqueidentifier);", "ALTER TABLE t ADD DEFAULT ISNULL(NEWSEQUENTIALID(), NEWID()) FOR f;", "302")]
    [InlineData("CREATE TABLE t(e int, v varchar(40), g uniqueidentifier);", "ALTER TABLE t ADD DEFAULT NEWSEQUENTIALID() FOR e;", "206")]
    [InlineData("CREATE TABLE t(e int, v varchar(40), g uniqueidentifier);", "ALTER TABLE t ADD DEFAULT NEWID() FOR e;", "206")]
    [InlineData("CREATE TABLE t(e int, v varchar(40), g uniqueidentifier);", "ALTER TABLE t ADD DEFAULT NEWSEQUENTIALID() FOR v;", "302")]
    [InlineData("CREATE TABLE t(e int, v varchar(40), g uniqueidentifier);", "ALTER TABLE t ADD DEFAULT CAST(NEWSEQUENTIALID() AS varchar(40)) FOR v;", "302")]
    [InlineData("CREATE TABLE t(a int IDENTITY, b int NULL DEFAULT 1, e int, v varchar(40), g uniqueidentifier, x xml);", "ALTER TABLE t ADD DEFAULT ISNULL(NEWSEQUENTIALID(), NEWID()) FOR g;", "302")]
    [InlineData("CREATE TABLE t(a int IDENTITY, b int NULL DEFAULT 1, e int, v varchar(40), g uniqueidentifier, x xml);", "ALTER TABLE t ADD DEFAULT ISNULL(NEWSEQUENTIALID(), NEWID()) FOR e;", "206")]
    [InlineData("CREATE TABLE t(a int IDENTITY, b int NULL DEFAULT 1, e int, v varchar(40), g uniqueidentifier, x xml);", "ALTER TABLE t ADD DEFAULT CAST(NEWSEQUENTIALID() AS varchar(40)) FOR e;", "302")]
    [InlineData("CREATE TABLE t(a int IDENTITY, b int NULL DEFAULT 1, e int, v varchar(40), g uniqueidentifier, x xml);", "ALTER TABLE t ADD DEFAULT (NEWSEQUENTIALID()) FOR v;", "302")]
    [InlineData("CREATE TABLE t(a int IDENTITY, b int NULL DEFAULT 1, e int, v varchar(40), g uniqueidentifier, x xml);", "ALTER TABLE t ADD DEFAULT NEWSEQUENTIALID() FOR x;", "206")]
    [InlineData("CREATE TABLE t(a int IDENTITY, b int NULL DEFAULT 1, e int, v varchar(40), g uniqueidentifier, x xml);", "ALTER TABLE t ADD DEFAULT NEWSEQUENTIALID() FOR b;", "1781")]
    [InlineData("CREATE TABLE t(a int IDENTITY, b int NULL DEFAULT 1, e int, v varchar(40), g uniqueidentifier, x xml);", "ALTER TABLE t ADD DEFAULT NEWID() FOR a;", "1754")]
    public void AlterTableAddRaisesTheEngineError(string table, string sql, string number) => Assert.Equal(number, AlterOutcome(table, sql));

    [Theory]
    [InlineData("CREATE TABLE t(a datetime2) WITH (DATA_DELETION = ON (FILTER_COLUMN = z, RETENTION_PERIOD = 1 DAY));", "47308")]
    [InlineData("CREATE TABLE t(a int) WITH (DATA_DELETION = ON (FILTER_COLUMN = a, RETENTION_PERIOD = 1 DAY));", "47307")]
    public void CreateTableDataDeletionRaisesTheEngineError(string sql, string number) => Raises(sql, number);

    [Fact]
    public void AlterTableWithoutAKnownTargetNamesItsStep() => StopsAt("ALTER TABLE t ADD c int;", "AlterTargetTable is not ported.");

    private static string AlterOutcome(string table, string sql)
    {
        var binder = new DdlStatementBinder(
            new BindSession { Settings = new BindSettings { LedgerDatabase = false } },
            StringComparer.OrdinalIgnoreCase)
        {
            AnsiNullDefaultOn = true,
        };
        var statements = ((TSqlScript)SqlScriptParser.ParseText("ddl.sql", $"{table}\n{sql}").Fragment!).Batches[0].Statements;
        Assert.Equal("TableCreationExecution is not ported.", Assert.Throws<NotSupportedException>(() => binder.Bind(statements[0])).Message);
        try
        {
            binder.Bind(statements[1]);
        }
        catch (EngineErrorException raised)
        {
            return raised.Number.ToString(System.Globalization.CultureInfo.InvariantCulture);
        }
        catch (NotSupportedException stopped)
        {
            return stopped.Message;
        }

        return string.Empty;
    }

    private static List<string>? Columns(int count) =>
        count == 0 ? null : Enumerable.Range(0, count).Select(i => $"c{i}").ToList();

    private static void Normalize(TableDefinitionNode[] definition) =>
        new ConstraintNormalization(
            new DdlStatementBinder(new BindSession(), StringComparer.OrdinalIgnoreCase),
            StringComparer.OrdinalIgnoreCase,
            "t").Normalize(definition);

    private static IndexDefinitionShape Shape(
        IReadOnlyList<string> keys,
        IReadOnlyList<string>? partition = null,
        IReadOnlyList<string>? order = null,
        bool unique = false,
        bool ignoreDuplicates = false) =>
        new(keys, null, partition, order, Clustered: false, unique, Columnstore: false, ignoreDuplicates);

    private static void Compiles(IndexDefinitionShape shape, BindSettings settings, int number)
    {
        var binder = new DdlStatementBinder(new BindSession(), StringComparer.OrdinalIgnoreCase);
        var compilation = new IndexDefinitionCompilation(binder, settings, StringComparer.OrdinalIgnoreCase);
        if (number == 0)
        {
            compilation.Compile(shape);
            return;
        }

        Assert.Equal(number, Assert.Throws<EngineErrorException>(() => compilation.Compile(shape)).Number);
    }

    [Theory]
    [InlineData("CREATE TABLE d.s.t(a int);", "DatabaseQualifiedTableName is not ported.")]
    [InlineData("CREATE TABLE t(a int) WITH (DATA_COMPRESSION = PAGE);", "TableOptionParse is not ported.")]
    [InlineData("CREATE TABLE t(a int, INDEX i (a) WHERE a > 0);", "InlineConstraintParse is not ported.")]
    public void UnportedTableFormsNameTheirStep(string sql, string step) => StopsAt(sql, step);

    [Theory]
    [InlineData("CREATE INDEX i ON t (a, b, A);", "1909")]
    [InlineData("CREATE INDEX i ON t (a) INCLUDE (b, a);", "1909")]
    [InlineData("CREATE INDEX i ON t (a) INCLUDE (b, c, b);", "1909")]
    [InlineData("CREATE CLUSTERED INDEX i ON t (a) INCLUDE (b);", "10601")]
    [InlineData("CREATE INDEX i ON t (c1,c2,c3,c4,c5,c6,c7,c8,c9,c10,c11,c12,c13,c14,c15,c16,c17,c18,c19,c20,c21,c22,c23,c24,c25,c26,c27,c28,c29,c30,c31,c32,c33);", "1904")]
    [InlineData("CREATE INDEX i ON t (a) ON ps (p, p);", "2703")]
    public void CreateIndexRaisesTheEngineError(string sql, string number) => Raises(sql, number);

    [Theory]
    [InlineData("CREATE INDEX i ON t (a) WITH (RESUMABLE = ON);", "11438")]
    [InlineData("CREATE INDEX i ON t (a) WITH (ONLINE = ON, RESUMABLE = ON, SORT_IN_TEMPDB = ON);", "11438")]
    [InlineData("CREATE INDEX i ON t (a) WITH (MAX_DURATION = 1);", "11431")]
    [InlineData("CREATE INDEX i ON t (a) WITH (MAX_DURATION = 0);", "11432")]
    [InlineData("CREATE INDEX i ON t (a) WITH (IGNORE_DUP_KEY = ON);", "1916")]
    [InlineData("ALTER INDEX i ON t REBUILD WITH (RESUMABLE = ON);", "11438")]
    [InlineData("ALTER INDEX i ON t REBUILD WITH (MAX_DURATION = 1);", "11431")]
    [InlineData("ALTER INDEX i ON t REBUILD WITH (MAX_DURATION = 10081);", "11432")]
    public void CreateAndAlterIndexOptionsRaiseTheEngineError(string sql, string number) => Raises(sql, number);

    [Theory]
    [InlineData("CREATE INDEX i ON t (a) WITH (ONLINE = ON, SORT_IN_TEMPDB = ON, MAXDOP = 1);")]
    [InlineData("CREATE INDEX i ON t (a) WITH (ONLINE = ON, RESUMABLE = ON, MAX_DURATION = 1);")]
    [InlineData("CREATE INDEX i ON t (a) WITH (RESUMABLE = OFF);")]
    public void AcceptedCreateIndexOptionsStopAtExecution(string sql) => StopsAt(sql, ExecutionStep);

    [Theory]
    [InlineData("ALTER INDEX i ON t REBUILD WITH (PAD_INDEX = ON, FILLFACTOR = 80, SORT_IN_TEMPDB = ON, ONLINE = ON, MAXDOP = 1);")]
    [InlineData("ALTER INDEX i ON t REBUILD WITH (ONLINE = ON, RESUMABLE = ON, MAX_DURATION = 1);")]
    [InlineData("ALTER INDEX i ON t SET (ALLOW_ROW_LOCKS = ON, OPTIMIZE_FOR_SEQUENTIAL_KEY = ON);")]
    [InlineData("ALTER INDEX i ON t REORGANIZE WITH (LOB_COMPACTION = ON);")]
    [InlineData("ALTER INDEX i ON t REBUILD PARTITION = ALL WITH (PAD_INDEX = ON);")]
    public void AcceptedAlterIndexOptionsStopAtExecution(string sql) => StopsAt(sql, "IndexAlterExecution is not ported.");

    [Theory]
    [InlineData("CREATE CLUSTERED INDEX i ON t (a) WITH (ONLINE = ON, RESUMABLE = ON);", "ResumableClusteredIndexFeatureSwitch is not ported.")]
    [InlineData("ALTER INDEX i ON t REBUILD WITH (ONLINE = ON (WAIT_AT_LOW_PRIORITY (MAX_DURATION = 1 MINUTES, ABORT_AFTER_WAIT = SELF)));", "IndexLowPriorityWait is not ported.")]
    public void UnportedIndexOptionsNameTheirStep(string sql, string step) => StopsAt(sql, step);

    [Theory]
    [InlineData("CREATE UNIQUE CLUSTERED INDEX i ON t (a, b);")]
    [InlineData("CREATE INDEX i ON t (c1,c2,c3,c4,c5,c6,c7,c8,c9,c10,c11,c12,c13,c14,c15,c16,c17) INCLUDE (d);")]
    public void CreateIndexWithoutACompileErrorStopsAtExecution(string sql) => StopsAt(sql, ExecutionStep);
}
