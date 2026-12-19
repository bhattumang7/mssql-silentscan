using Microsoft.SqlServer.TransactSql.ScriptDom;
using SilentScan.Core.Catalog;
using SilentScan.Core.Common;
using SilentScan.Core.Lineage;
using SilentScan.Core.Parsing;
using SilentScan.Core.Predicates.Normalization;
using SilentScan.Core.TypeInference;

namespace SilentScan.Core.Predicates;

public static class OrderByCollationTertiaryKeyScanner
{
    private static readonly IReadOnlyDictionary<string, ResolvedRelation> EmptyResolvedViews = new Dictionary<string, ResolvedRelation>();

    internal static readonly HashSet<string> TertiarySortCollations = new(StringComparer.OrdinalIgnoreCase)
    {
        "SQL_Latin1_General_Pref_CP437_CI_AS",
        "SQL_Latin1_General_CP437_CI_AI",
        "SQL_Latin1_General_Pref_CP850_CI_AS",
        "SQL_Latin1_General_CP850_CI_AI",
        "SQL_1xCompat_CP850_CI_AS",
        "SQL_Latin1_General_Pref_CP1_CI_AS",
        "SQL_Latin1_General_CP1_CI_AI",
        "SQL_AltDiction_Pref_CP850_CI_AS",
        "SQL_AltDiction_CP850_CI_AI",
        "SQL_Scandinavian_Pref_CP850_CI_AS",
        "SQL_Latin1_General_CP1250_CI_AS",
        "SQL_Czech_CP1250_CI_AS",
        "SQL_Hungarian_CP1250_CI_AS",
        "SQL_Polish_CP1250_CI_AS",
        "SQL_Romanian_CP1250_CI_AS",
        "SQL_Croatian_CP1250_CI_AS",
        "SQL_Slovak_CP1250_CI_AS",
        "SQL_Slovenian_CP1250_CI_AS",
        "SQL_Latin1_General_CP1251_CI_AS",
        "SQL_Ukrainian_CP1251_CI_AS",
        "SQL_Latin1_General_CP1253_CS_AS",
        "SQL_Latin1_General_CP1253_CI_AS",
        "SQL_Latin1_General_CP1254_CI_AS",
        "SQL_Latin1_General_CP1256_CI_AS",
        "SQL_Latin1_General_CP1257_CI_AS",
        "SQL_Estonian_CP1257_CI_AS",
        "SQL_Latvian_CP1257_CI_AS",
        "SQL_Lithuanian_CP1257_CI_AS",
        "SQL_Danish_Pref_CP1_CI_AS",
        "SQL_SwedishPhone_Pref_CP1_CI_AS",
        "SQL_SwedishStd_Pref_CP1_CI_AS",
        "SQL_Icelandic_Pref_CP1_CI_AS",
    };

    public static IReadOnlyList<OrderByCollationTertiaryKeyFinding> Scan(SqlParseResult parseResult, DatabaseCatalog catalog)
    {
        var rule = CreateRule(parseResult.SourcePath, catalog);
        var walker = new ModuleWalker(parseResult.SourcePath, catalog, EmptyResolvedViews, rules: [rule]);
        parseResult.Fragment.Accept(walker);
        return Harvest(rule);
    }

    internal static Visitor CreateRule(string sourcePath, DatabaseCatalog catalog) => new(sourcePath, catalog);

    internal static IReadOnlyList<OrderByCollationTertiaryKeyFinding> Harvest(Visitor rule) =>
        [
            .. rule.Findings
                .OrderBy(f => f.SourcePath, StringComparer.Ordinal)
                .ThenBy(f => f.Line)
                .ThenBy(f => f.Column),
        ];

    internal sealed class Visitor(string sourcePath, DatabaseCatalog catalog) : IModuleRule
    {
        public List<OrderByCollationTertiaryKeyFinding> Findings { get; } = [];

        public void OnEnterQuerySpecificationScope(QuerySpecification node, ScopeChain scopeChain, ModuleWalker walker)
        {
            if (node.OrderByClause is not { } orderBy
                || node.UniqueRowFilter == UniqueRowFilter.Distinct
                || node.GroupByClause is not null
                || node.HavingClause is not null
                || node.FromClause is not { TableReferences: [NamedTableReference { TableHints.Count: 0 } reference] }
                || reference.SchemaObject.BaseIdentifier is null
                || reference.TableSampleClause is not null
                || reference.TemporalClause is not null
                || PredicateSurvivalAnalyzer.IsUnsatisfiable(node.WhereClause?.SearchCondition, columnRef => walker.ResolveColumnFacts(columnRef, scopeChain)))
            {
                return;
            }

            var qualifiedName = catalog.Find(SchemaObjectNameHelper.Qualify(reference.SchemaObject), walker.CurrentProcScope)?.QualifiedName;
            if (qualifiedName is null || catalog.Find(qualifiedName) is not { Kind: CatalogTableKind.Table, IsMemoryOptimized: false } table)
            {
                return;
            }

            var tableNames = new[] { reference.Alias?.Value ?? reference.SchemaObject.BaseIdentifier.Value };
            var keys = new List<(string Column, bool Descending)>();
            foreach (var element in orderBy.OrderByElements)
            {
                if (ReadColumn(element.Expression, tableNames) is not { } key)
                {
                    return;
                }

                keys.Add((key, element.SortOrder == SortOrder.Descending));
            }

            var referenced = new List<string>(keys.Select(k => k.Column));
            foreach (var selectElement in node.SelectElements)
            {
                if (selectElement is not SelectScalarExpression { Expression: { } expression } || ReadColumn(expression, tableNames) is not { } selected)
                {
                    return;
                }

                referenced.Add(selected);
            }

            if (node.WhereClause is { } where)
            {
                var collector = new WhereColumnCollector(tableNames);
                where.SearchCondition.Accept(collector);
                if (collector.Unsupported)
                {
                    return;
                }

                referenced.AddRange(collector.Columns);
            }

            var comparer = catalog.IdentifierComparer;
            var flaggedKeys = keys
                .Select(k => table.FindColumn(k.Column, comparer))
                .Where(c => c is not null && IsTertiaryColumn(c))
                .ToList();
            if (flaggedKeys.Count != 1 || flaggedKeys[0] is not { } flagged)
            {
                return;
            }

            var clusteredKey = table.Indexes.FirstOrDefault(i => i.IsClustered && !i.IsColumnstore)?.KeyColumns ?? [];
            foreach (var index in table.Indexes)
            {
                if (IsUsable(index) && DeliversOrder(index, keys, comparer) && Covers(index, clusteredKey, referenced, comparer))
                {
                    Findings.Add(new OrderByCollationTertiaryKeyFinding(
                        table.QualifiedName,
                        flagged.Name,
                        CollationNameOf(flagged)!,
                        index.Name ?? table.Name,
                        sourcePath,
                        orderBy.StartLine,
                        orderBy.StartColumn));
                    return;
                }
            }
        }

        private bool IsTertiaryColumn(CatalogColumn column) =>
            column.Type is { Category: SqlTypeCategory.Char or SqlTypeCategory.VarChar, IsMax: false }
            && CollationNameOf(column) is { } name
            && TertiarySortCollations.Contains(name);

        private string? CollationNameOf(CatalogColumn column) => column.Type?.Collation?.Name ?? catalog.DefaultCollation?.Name;

        private static bool IsUsable(CatalogIndex index) =>
            !index.IsFiltered && !index.IsDisabled && !index.IsColumnstore && !index.IsXmlIndex && !index.IsSpatialIndex
            && !index.IsJsonIndex && !index.IsVectorIndex && !index.IsHash;

        private static bool DeliversOrder(CatalogIndex index, List<(string Column, bool Descending)> keys, StringComparer comparer)
        {
            if (index.KeyColumns.Count < keys.Count)
            {
                return false;
            }

            var sameDirection = true;
            var reversed = true;
            for (var i = 0; i < keys.Count; i++)
            {
                if (!comparer.Equals(index.KeyColumns[i], keys[i].Column))
                {
                    return false;
                }

                var indexDescending = i < index.KeyColumnIsDescending.Count && index.KeyColumnIsDescending[i];
                sameDirection &= indexDescending == keys[i].Descending;
                reversed &= indexDescending != keys[i].Descending;
            }

            return sameDirection || reversed;
        }

        private static bool Covers(CatalogIndex index, IReadOnlyList<string> clusteredKey, List<string> referenced, StringComparer comparer) =>
            referenced.All(column =>
                index.KeyColumns.Contains(column, comparer)
                || index.IncludedColumns.Contains(column, comparer)
                || clusteredKey.Contains(column, comparer));

        private static string? ReadColumn(ScalarExpression expression, string[] tableNames)
        {
            if (expression is not ColumnReferenceExpression { ColumnType: ColumnType.Regular, Collation: null, MultiPartIdentifier.Identifiers: { Count: > 0 } identifiers })
            {
                return null;
            }

            if (identifiers.Count == 1)
            {
                return identifiers[0].Value;
            }

            return identifiers.Count == 2 && tableNames.Contains(identifiers[0].Value, StringComparer.OrdinalIgnoreCase)
                ? identifiers[1].Value
                : null;
        }

        private sealed class WhereColumnCollector(string[] tableNames) : TSqlFragmentVisitor
        {
            public List<string> Columns { get; } = [];

            public bool Unsupported { get; private set; }

            public override void Visit(ColumnReferenceExpression node)
            {
                if (ReadColumn(node, tableNames) is { } column)
                {
                    Columns.Add(column);
                }
                else
                {
                    Unsupported = true;
                }
            }

            public override void Visit(ScalarSubquery node) => Unsupported = true;

            public override void Visit(FunctionCall node) => Unsupported = true;

            public override void Visit(InPredicate node)
            {
                if (node.Subquery is not null)
                {
                    Unsupported = true;
                }
            }

            public override void Visit(ExistsPredicate node) => Unsupported = true;

            public override void Visit(VariableReference node)
            {
            }
        }
    }
}
