using Microsoft.SqlServer.TransactSql.ScriptDom;
using SilentScan.Core.Catalog;
using SilentScan.Core.Optimizer.Algebrizer;
using SilentScan.Core.Optimizer.Ir;
using SilentScan.Core.Optimizer.Ir.Operators;
using SilentScan.Core.Parsing;

namespace SilentScan.Tests.Optimizer;

public sealed class TableHintBindingPipelineTests
{
    private const string Schema = "CREATE TABLE a(id int NOT NULL, k int NULL);";

    [Fact]
    public void ParsedHintsReachTheBoundTable()
    {
        var (session, binder, tree) = Build("SELECT id FROM a WITH (NOLOCK, INDEX(1));");

        binder.Bind(tree);

        var table = Get(tree)!.Table!;
        Assert.Equal((0x40UL, 1), (table.Hints!.EffectiveFlags, table.Hints.Indexes.Count));
        Assert.True(table.HasIndexHint);
        Assert.Empty(session.Errors.Raised);
    }

    [Fact]
    public void AModificationTargetRefusesNoLockWhileTheTreeIsBuilt()
    {
        var catalog = CatalogBuilder.Build([SqlScriptParser.ParseText("ddl.sql", Schema)]);
        var statement = ((TSqlScript)SqlScriptParser.ParseText("q.sql", "DELETE a WITH (NOLOCK);").Fragment).Batches[0].Statements.OfType<DeleteStatement>().Single();
        var session = BindSession.For(catalog);
        var binder = new SelectBinder(session);

        var raised = Assert.Throws<EngineErrorException>(() => new QueryTreeBuilder(session, binder.Arena).Build(statement));

        Assert.Equal(1065, raised.Number);
    }

    private static (BindSession Session, SelectBinder Binder, BoundExpression Tree) Build(string sql)
    {
        var catalog = CatalogBuilder.Build([SqlScriptParser.ParseText("ddl.sql", Schema)]);
        var statement = ((TSqlScript)SqlScriptParser.ParseText("q.sql", sql).Fragment).Batches[0].Statements.OfType<SelectStatement>().Single();
        var session = BindSession.For(catalog);
        var binder = new SelectBinder(session);
        return (session, binder, new QueryTreeBuilder(session, binder.Arena).Build(statement));
    }

    private static GetOperator? Get(BoundExpression node) =>
        node.Operator as GetOperator ?? node.Children.OfType<BoundExpression>().Select(Get).FirstOrDefault(found => found is not null);
}
