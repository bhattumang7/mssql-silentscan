using Microsoft.SqlServer.TransactSql.ScriptDom;
using SilentScan.Core.Catalog;
using SilentScan.Core.Optimizer.Algebrizer;
using SilentScan.Core.Optimizer.Engine;
using SilentScan.Core.Optimizer.Ir;
using SilentScan.Core.Parsing;

namespace SilentScan.Core.Optimizer.Cardinality;

public static class FilterDefinitionParser
{
    public static IFilterPredicate? ParseFilterDefinition(string filterDefinition, CatalogTable table)
    {
        ArgumentNullException.ThrowIfNull(table);
        if (string.IsNullOrWhiteSpace(filterDefinition))
        {
            return null;
        }

        var parsed = SqlScriptParser.ParseText("filter.sql", $"SELECT 1 FROM [__filter_target] WHERE {filterDefinition};");
        if (parsed.HasErrors
            || parsed.Fragment is not TSqlScript { Batches: [{ Statements: [SelectStatement { QueryExpression: QuerySpecification { WhereClause.SearchCondition: { } condition } }] }] })
        {
            return null;
        }

        var colTable = new ColRefTable();
        var colMap = new Dictionary<string, ColRefId>(StringComparer.OrdinalIgnoreCase);
        foreach (var col in table.Columns)
        {
            colMap[col.Name] = colTable.AllocateBaseColumn(table, col, "__filter_target");
        }

        var scalar = SqlAlgebrizer.BindStandaloneFilter(condition, colMap, colTable);
        return EngineCardinalityBridge.ToFilterPredicate(ComparisonConstantConversion.Apply(scalar, colTable), colTable);
    }
}
