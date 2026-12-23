using Microsoft.SqlServer.TransactSql.ScriptDom;
using SilentScan.Core.Catalog;
using SilentScan.Core.Optimizer.Algebrizer;
using SilentScan.Core.Optimizer.Engine.Rules;
using SilentScan.Core.Optimizer.Ir;
using SilentScan.Core.Parsing;

namespace SilentScan.Tests.Unit;

public sealed class NonSargablePredicatePushTests
{
    private const string Schema = "CREATE TABLE dbo.T (Id int NOT NULL PRIMARY KEY, A int NULL, V varchar(20) NULL, M varchar(max) NULL);";

    [Theory]
    [InlineData("upper(V) = 'A'", true)]
    [InlineData("reverse(V) = 'a'", true)]
    [InlineData("abs(A) = 1", true)]
    [InlineData("V LIKE '%a%'", true)]
    [InlineData("CASE WHEN A = 1 THEN 1 ELSE 0 END = 1", true)]
    [InlineData("isnull(A, 0) = 1", true)]
    [InlineData("concat(V, 'a') = 'aa'", false)]
    [InlineData("format(A, 'd') = '1'", false)]
    [InlineData("object_name(A) = 'T'", false)]
    [InlineData("upper(M) = 'A'", false)]
    public void A_builtin_is_pushed_when_the_engine_flags_it(string predicate, bool pushed)
    {
        var (bound, colRefs) = Bind(predicate);

        Assert.Equal(pushed, NonSargablePredicatePush.CanPush(bound, colRefs));
    }

    [Theory]
    [InlineData(15, true)]
    [InlineData(16, false)]
    public void A_conjunct_is_pushed_up_to_48_nodes(int comparisons, bool pushed)
    {
        var disjunction = string.Join(" OR ", Enumerable.Range(1, comparisons).Select(value => $"A = {value}"));
        var (predicate, colRefs) = Bind(disjunction);

        Assert.Equal(pushed, NonSargablePredicatePush.CanPush(predicate, colRefs));
    }

    [Fact]
    public void The_node_limit_applies_to_each_conjunct_separately()
    {
        var disjunction = string.Join(" OR ", Enumerable.Range(1, 15).Select(value => $"A = {value}"));
        var (predicate, colRefs) = Bind($"({disjunction}) AND ({disjunction})");

        Assert.True(NonSargablePredicatePush.CanPush(predicate, colRefs));
    }

    private static (ScalarOp Predicate, ColRefTable ColRefs) Bind(string predicate)
    {
        var catalog = CatalogBuilder.Build([SqlScriptParser.ParseText("schema.sql", Schema)]);
        var parsed = SqlScriptParser.ParseText("query.sql", $"SELECT Id FROM dbo.T WHERE {predicate};");
        var statement = (SelectStatement)((TSqlScript)parsed.Fragment!).Batches[0].Statements[0];
        var bound = SqlAlgebrizer.Bind(statement, catalog);
        var root = bound.Root;
        while (root is RelProject project)
        {
            root = project.Child;
        }

        return (Assert.IsType<RelSelect>(root).Predicate, bound.ColRefs);
    }
}
