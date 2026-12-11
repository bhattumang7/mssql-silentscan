using Microsoft.SqlServer.TransactSql.ScriptDom;
using SilentScan.Core.Common;
using SilentScan.Core.TypeInference;

namespace SilentScan.Core.Catalog;

internal static class ComputedColumnTypeResolver
{
    public static List<CatalogColumn> ResolveAll(
        List<CatalogColumn> columns, IReadOnlyDictionary<string, ScalarExpression> computedExpressions, IReadOnlyDictionary<string, SqlType>? typeAliases,
        StringComparer? identifierComparer = null, DatabaseCatalog? catalog = null, IReadOnlyList<CatalogColumn>? existingColumns = null)
    {
        if (computedExpressions.Count == 0)
        {
            return columns;
        }

        var comparer = identifierComparer ?? StringComparer.OrdinalIgnoreCase;
        for (var iteration = 0; iteration < computedExpressions.Count; iteration++)
        {
            var typesByName = new Dictionary<string, SqlType?>(comparer);
            if (existingColumns is not null)
            {
                foreach (var c in existingColumns)
                {
                    if (c.Type is not null)
                    {
                        typesByName[c.Name] = c.Type;
                    }
                }
            }

            foreach (var c in columns)
            {
                if (c.Type is not null)
                {
                    typesByName[c.Name] = c.Type;
                }
            }

            if (!TryResolveOnePass(columns, computedExpressions, typesByName, typeAliases, catalog, out var next))
            {
                break;
            }

            columns = next;
        }

        return columns;
    }

    private static bool TryResolveOnePass(
        List<CatalogColumn> columns, IReadOnlyDictionary<string, ScalarExpression> computedExpressions,
        Dictionary<string, SqlType?> typesByName, IReadOnlyDictionary<string, SqlType>? typeAliases, DatabaseCatalog? catalog, out List<CatalogColumn> result)
    {
        var progressed = false;
        var next = new List<CatalogColumn>(columns.Count);

        foreach (var column in columns)
        {
            if (column.Type is not null || !computedExpressions.TryGetValue(column.Name, out var expression))
            {
                next.Add(column);
                continue;
            }

            var resolved = Resolve(expression, typesByName, typeAliases, catalog);
            if (resolved is null)
            {
                next.Add(column);
                continue;
            }

            progressed = true;
            next.Add(column with { Type = resolved });
        }

        result = progressed ? next : columns;
        return progressed;
    }

    private static SqlType? Resolve(
        ScalarExpression expression, IReadOnlyDictionary<string, SqlType?> columnTypes, IReadOnlyDictionary<string, SqlType>? typeAliases, DatabaseCatalog? catalog) =>
        TypeInference.ExpressionTypeInferencer.Resolve(expression, e => ResolveLeaf(e, columnTypes, catalog), typeAliases);

    private static SqlType? ResolveLeaf(
        ScalarExpression expression, IReadOnlyDictionary<string, SqlType?> columnTypes, DatabaseCatalog? catalog) => expression switch
    {
        ColumnReferenceExpression { MultiPartIdentifier.Identifiers: [.., { } last] } =>
            columnTypes.GetValueOrDefault(last.Value),

        FunctionCall call when catalog is not null =>
            catalog.TryGetScalarFunctionReturnType(SchemaObjectNameHelper.QualifyFunctionCall(call), out var udfType)
                ? udfType
                : null,

        _ => null,
    };
}
