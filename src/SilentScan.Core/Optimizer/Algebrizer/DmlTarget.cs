using Microsoft.SqlServer.TransactSql.ScriptDom;
using SilentScan.Core.Catalog;
using SilentScan.Core.Common;
using SilentScan.Core.Optimizer.Engine;

namespace SilentScan.Core.Optimizer.Algebrizer;

public sealed record DmlTarget(HalloweenStatementType Statement, CatalogTable Table, string? UnsupportedShape)
{
    public static DmlTarget? From(TSqlStatement statement, DatabaseCatalog catalog)
    {
        ArgumentNullException.ThrowIfNull(statement);
        ArgumentNullException.ThrowIfNull(catalog);
        return statement switch
        {
            InsertStatement { InsertSpecification: { InsertSource: SelectInsertSource source } spec } insert =>
                Resolve(HalloweenStatementType.Insert, spec.Target, catalog, Unsupported(insert.WithCtesAndXmlNamespaces, source.Select, queries: 1)),
            DeleteStatement delete =>
                Resolve(
                    HalloweenStatementType.Delete,
                    delete.DeleteSpecification.Target,
                    catalog,
                    delete.DeleteSpecification.FromClause is null
                        ? Unsupported(delete.WithCtesAndXmlNamespaces, delete, queries: 0)
                        : "DELETE with a second FROM clause is not ported"),
            _ => null,
        };
    }

    private static DmlTarget? Resolve(HalloweenStatementType statement, TableReference target, DatabaseCatalog catalog, string? unsupportedShape) =>
        target is NamedTableReference named
        && catalog.Find(catalog.ResolveSynonymName(SchemaObjectNameHelper.Qualify(named.SchemaObject))) is { } table
            ? new DmlTarget(statement, table, unsupportedShape)
            : null;

    private static string? Unsupported(WithCtesAndXmlNamespaces? withClause, TSqlFragment fragment, int queries)
    {
        if (withClause is not null)
        {
            return "a common table expression is not ported";
        }

        var shape = new ReadShape();
        fragment.Accept(shape);
        if (shape.Queries != queries)
        {
            return "a subquery or set operator is not ported";
        }

        return shape.CallsUserFunction ? "a user function call is not ported" : null;
    }

    private sealed class ReadShape : TSqlFragmentVisitor
    {
        public int Queries { get; private set; }

        public bool CallsUserFunction { get; private set; }

        public override void Visit(QuerySpecification node) => Queries++;

        public override void Visit(FunctionCall node) => CallsUserFunction |= node.CallTarget is not null;
    }
}
