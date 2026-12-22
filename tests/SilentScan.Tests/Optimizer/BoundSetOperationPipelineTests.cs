using Microsoft.SqlServer.TransactSql.ScriptDom;
using SilentScan.Core.Catalog;
using SilentScan.Core.Optimizer.Algebrizer;
using SilentScan.Core.Optimizer.Ir;
using SilentScan.Core.Parsing;

namespace SilentScan.Tests.Optimizer;

public sealed class BoundSetOperationPipelineTests
{
    private const string Schema = """
        CREATE TABLE a(id int NOT NULL, k varchar(10) COLLATE SQL_Latin1_General_CP1_CI_AS, g uniqueidentifier NOT NULL);
        CREATE TABLE b(id bigint, n nvarchar(20) COLLATE SQL_Latin1_General_CP1_CI_AS);
        """;

    private static IReadOnlyList<BoundOutputColumn> Bind(string sql)
    {
        var catalog = CatalogBuilder.Build([SqlScriptParser.ParseText("ddl.sql", Schema)]);
        var statement = ((TSqlScript)SqlScriptParser.ParseText("q.sql", sql).Fragment).Batches[0].Statements.OfType<SelectStatement>().Single();
        var session = BindSession.For(catalog);
        var binder = new SelectBinder(session);
        return binder.Bind(new QueryTreeBuilder(session, binder.Arena).Build(statement));
    }

    [Theory]
    [InlineData("SELECT id FROM a UNION ALL SELECT id FROM b;", 127, false)]
    [InlineData("SELECT id FROM a UNION SELECT id FROM a;", 56, true)]
    [InlineData("SELECT k FROM a UNION SELECT n FROM b;", 231, false)]
    [InlineData("SELECT d.id FROM (SELECT id FROM a UNION SELECT id FROM b) d;", 127, false)]
    public void TheColumnTakesTheDominantType(string sql, int type, bool notNull)
    {
        var column = Assert.Single(Bind(sql));

        Assert.Equal(type, column.Type.Xvt);
        Assert.Equal(notNull, (column.Type.Flags & 1) != 0);
    }

    [Fact]
    public void TheNamesComeFromTheFirstBranch()
    {
        var output = Bind("SELECT id AS first, k FROM a UNION ALL SELECT id, n FROM b UNION ALL SELECT id, k FROM a;");

        Assert.Equal(["first", "k"], output.Select(column => column.Name));
    }

    [Theory]
    [InlineData("SELECT id FROM a UNION SELECT id, k FROM a;", 205)]
    [InlineData("SELECT g FROM a UNION SELECT id FROM a;", 206)]
    [InlineData("SELECT d.id FROM (SELECT id, id FROM a UNION SELECT id, id FROM a) d;", 8156)]
    public void ReportsTheEngineErrorNumber(string sql, int number)
    {
        Assert.Equal(number, Assert.Throws<EngineErrorException>(() => Bind(sql)).Number);
    }

    [Theory]
    [InlineData("SELECT id FROM a INTERSECT SELECT id FROM b;")]
    [InlineData("SELECT id FROM a EXCEPT SELECT id FROM b;")]
    [InlineData("SELECT id FROM a INTERSECT SELECT id FROM b INTERSECT SELECT id FROM a;")]
    public void StopsAtTheSemiJoinPredicates(string sql)
    {
        var refused = Assert.Throws<NotSupportedException>(() => Bind(sql));

        Assert.Equal("semi-join predicates of INTERSECT and EXCEPT", refused.Message);
    }

    [Theory]
    [InlineData(true, 5335)]
    [InlineData(false, 0)]
    public void AUnionOfANonComparableTypeIsRefused(bool raise, int number)
    {
        var session = BindSession.For(CatalogBuilder.Build([SqlScriptParser.ParseText("ddl.sql", Schema)]));
        var xml = new AlgTypeInfo(TypeInfoConstruction.Init(TdsTypeCode.Xml), 0, 0);

        var derived = DominantType.Derive([xml, xml], [null, null], DominantOperator.Union, false, raise, session, out _);

        Assert.False(derived);
        Assert.Equal(number, session.Errors.Raised.Select(error => error.Number).SingleOrDefault());
    }

    [Theory]
    [InlineData(TdsTypeCode.SqlInt, TdsTypeCode.BigInt, -1)]
    [InlineData(TdsTypeCode.BigInt, TdsTypeCode.SqlInt, 1)]
    [InlineData(TdsTypeCode.SqlInt, TdsTypeCode.SqlInt, 0)]
    [InlineData(TdsTypeCode.SqlChar, TdsTypeCode.VarChar, -1)]
    [InlineData(TdsTypeCode.NChar, TdsTypeCode.NVarChar, -1)]
    [InlineData(TdsTypeCode.Binary, TdsTypeCode.VarBinary, -1)]
    [InlineData(TdsTypeCode.VarChar, TdsTypeCode.NVarChar, -1)]
    public void SetOrderingReversesWithinAFamily(byte first, byte second, int sign)
    {
        var compared = UnionType.CompareForSetOperation(TypeInfoConstruction.Init(first), TypeInfoConstruction.Init(second));

        Assert.Equal(sign, Math.Sign(compared));
    }
}
