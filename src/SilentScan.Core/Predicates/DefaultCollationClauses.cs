using Microsoft.SqlServer.TransactSql.ScriptDom;
using SilentScan.Core.Catalog;

namespace SilentScan.Core.Predicates;

internal static class DefaultCollationClauses
{
    public static void Resolve(TSqlFragment root, DatabaseCatalog catalog)
    {
        if (catalog.DefaultCollation?.Name is { } name)
        {
            lock (root)
            {
                root.Accept(new Resolver(name));
            }
        }
    }

    private sealed class Resolver(string databaseCollation) : TSqlFragmentVisitor
    {
        public override void Visit(PrimaryExpression node)
        {
            if (node.Collation?.Value is { } written
                && (written.Equals("DATABASE_DEFAULT", StringComparison.OrdinalIgnoreCase)
                    || written.Equals("CATALOG_DEFAULT", StringComparison.OrdinalIgnoreCase)))
            {
                node.Collation.Value = databaseCollation;
            }
        }
    }
}
