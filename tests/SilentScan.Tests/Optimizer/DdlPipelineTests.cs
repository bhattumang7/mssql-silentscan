using SilentScan.Core.Catalog;
using SilentScan.Core.Optimizer.Ir;
using SilentScan.Core.Parsing;
using Microsoft.SqlServer.TransactSql.ScriptDom;
using SilentScan.Core.Predicates;

namespace SilentScan.Tests.Optimizer;

public sealed class DdlPipelineTests
{
    private const string ColumnStep = "ColumnCompilation is not ported.";

    private const string ExecutionStep = "IndexCreationExecution is not ported.";

    private static BoundPipelineRecord Run(string sql)
    {
        var parsed = new[] { SqlScriptParser.ParseText("ddl.sql", sql) };
        var shadow = new BoundPipelineShadow();
        shadow.Run(parsed, CatalogBuilder.Build(parsed));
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
    [InlineData("CREATE TABLE t(a int REFERENCES r (x), b int, c int, FOREIGN KEY (b, c) REFERENCES r (x, y));")]
    [InlineData("CREATE TABLE #t(a int CONSTRAINT c DEFAULT 1, b int CONSTRAINT d DEFAULT 2, INDEX i (a));")]
    [InlineData("CREATE TABLE t(a varchar(max), b decimal(38, 38), c time(7), d char(8000));")]
    public void CreateTableWithoutAnErrorStopsAtColumnCompilation(string sql) => StopsAt(sql, ColumnStep);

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
