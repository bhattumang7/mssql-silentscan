using System.Text.RegularExpressions;
using Microsoft.SqlServer.TransactSql.ScriptDom;
using SilentScan.Core.Catalog;
using SilentScan.Core.Parsing;

namespace SilentScan.Core.Predicates;

internal sealed class FilteredIndexFilter
{
    private FilteredIndexFilter(IReadOnlyDictionary<string, ColumnSet> columns) => Columns = columns;

    public IReadOnlyDictionary<string, ColumnSet> Columns { get; }

    public bool IsMentionedIn(string definitionText) =>
        Columns.Keys.Any(column => Regex.IsMatch(
            definitionText, @"(?<!\w)" + Regex.Escape(column) + @"(?!\w)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1)));

    public static FilteredIndexFilter? TryParse(string definition, int? compatibilityLevel, CatalogTable table, StringComparer comparer)
    {
        var result = SqlScriptParser.ParseText("filter-definition.sql", $"SELECT 1 WHERE {definition};", initialQuotedIdentifiers: true, compatibilityLevel);
        if (result.HasErrors
            || result.Fragment is not TSqlScript { Batches: [{ Statements: [SelectStatement { QueryExpression: QuerySpecification { WhereClause.SearchCondition: { } condition } }] }] })
        {
            return null;
        }

        var builder = new FilteredIndexConstraintBuilder(new TableColumnResolver(table, comparer));
        var columns = new Dictionary<string, ColumnSet>(comparer);
        if (PredicateTreeWalker.FlattenAnd(condition).Any(conjunct => !TryAdd(columns, builder.Convert(conjunct))))
        {
            return null;
        }

        return columns.Count == 0 ? null : new FilteredIndexFilter(columns);
    }

    private static bool TryAdd(Dictionary<string, ColumnSet> columns, ConjunctConstraint constraint)
    {
        if (constraint is not { Kind: ConjunctKind.Constraint, Column: { } column, Set: { UsesParameter: false } set })
        {
            return false;
        }

        var combined = columns.TryGetValue(column, out var existing) ? existing.IntersectWith(set) : set;
        if (combined is null || combined.IsContradiction)
        {
            return false;
        }

        columns[column] = combined;
        return true;
    }

    private sealed class TableColumnResolver(CatalogTable table, StringComparer comparer) : IFilterColumnResolver
    {
        public ColumnTarget? Resolve(ColumnReferenceExpression column) =>
            table.FindColumn(column.MultiPartIdentifier.Identifiers[^1].Value, comparer) is { } found
                ? new ColumnTarget(found.Name, found.Type)
                : null;

        public bool MayReference(ColumnReferenceExpression column) => Resolve(column) is not null;
    }
}
