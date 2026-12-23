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
    [InlineData("CREATE TABLE t(a int PRIMARY KEY WITH (DATA_COMPRESSION = PAGE));", "InlineConstraintParse is not ported.")]
    [InlineData("CREATE TABLE t(a int) ON scheme (a);", "TableOptionParse is not ported.")]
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
    [InlineData("CREATE UNIQUE CLUSTERED INDEX i ON t (a, b);")]
    [InlineData("CREATE INDEX i ON t (c1,c2,c3,c4,c5,c6,c7,c8,c9,c10,c11,c12,c13,c14,c15,c16,c17) INCLUDE (d);")]
    public void CreateIndexWithoutACompileErrorStopsAtExecution(string sql) => StopsAt(sql, ExecutionStep);
}
