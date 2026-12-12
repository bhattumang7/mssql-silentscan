using Microsoft.SqlServer.TransactSql.ScriptDom;
using SilentScan.Core.Catalog;
using SilentScan.Core.Diagnostics;
using SilentScan.Core.TypeInference;
using SilentScan.Core.Common;
using SilentScan.Core.Parsing;

namespace SilentScan.Core.Lineage;

public static class FromScopeResolver
{
    private const string FromTableReferenceConstructKind = "FROM table reference";

    internal readonly record struct ResolutionContext(
        DatabaseCatalog Catalog,
        IReadOnlyDictionary<string, ResolvedRelation> ResolvedViews,
        string SourcePath,
        SkipLedger? Ledger,
        IReadOnlyDictionary<string, ResolvedRelation> CteRelations,
        string? ProcScope,
        IReadOnlyDictionary<string, IReadOnlyList<string>>? CallerScopeByCalleeScope = null,
        IReadOnlyList<(IReadOnlyDictionary<string, ScopeEntry> ByAlias, IReadOnlyList<ScopeEntry> Ordered)>? OuterScopes = null);

    public static (Dictionary<string, ScopeEntry> ByAlias, List<ScopeEntry> Ordered) Resolve(
        FromClause? fromClause,
        DatabaseCatalog catalog,
        IReadOnlyDictionary<string, ResolvedRelation> resolvedViews,
        string sourcePath,
        SkipLedger? ledger,
        IReadOnlyDictionary<string, ResolvedRelation> cteRelations,
        string? procScope) =>
        Resolve(fromClause, new ResolutionContext(catalog, resolvedViews, sourcePath, ledger, cteRelations, procScope));

    internal static (Dictionary<string, ScopeEntry> ByAlias, List<ScopeEntry> Ordered) Resolve(FromClause? fromClause, ResolutionContext context)
    {
        var byAlias = new Dictionary<string, ScopeEntry>(context.Catalog.IdentifierComparer);
        var ordered = new List<ScopeEntry>();

        if (fromClause is null)
        {
            return (byAlias, ordered);
        }

        foreach (var tableReference in fromClause.TableReferences)
        {
            AddResolved(tableReference, context, aliasOverride: null, byAlias, ordered);
        }

        return (byAlias, ordered);
    }

    internal static (Dictionary<string, ScopeEntry> ByAlias, List<ScopeEntry> Ordered) ResolveForDataModification(
        TableReference target, FromClause? extraFromClause, ResolutionContext context)
    {
        if (extraFromClause is not null)
        {
            var fromScope = Resolve(extraFromClause, context);
            if (!TargetBindsToFromEntry(target, extraFromClause, context))
            {
                AddResolved(target, context, aliasOverride: null, fromScope.ByAlias, fromScope.Ordered);
            }

            return fromScope;
        }

        var byAlias = new Dictionary<string, ScopeEntry>(context.Catalog.IdentifierComparer);
        var ordered = new List<ScopeEntry>();
        AddResolved(target, context, aliasOverride: null, byAlias, ordered);
        return (byAlias, ordered);
    }

    private const int TargetNotInFrom = -1;

    private const int TargetKindUnmodeled = -2;

    private static bool TargetBindsToFromEntry(TableReference target, FromClause fromClause, ResolutionContext context) =>
        BoundFromLeafIndex(target, fromClause, context) != TargetNotInFrom;

    internal static ScopeEntry? ResolveDataModificationTargetEntry(
        TableReference target, FromClause? extraFromClause, IReadOnlyList<ScopeEntry> ordered, ResolutionContext context)
    {
        if (extraFromClause is null)
        {
            return ordered.Count > 0 ? ordered[0] : null;
        }

        var index = BoundFromLeafIndex(target, extraFromClause, context);
        return index switch
        {
            TargetNotInFrom => ordered.Count > 0 ? ordered[^1] : null,
            TargetKindUnmodeled => null,
            _ => index < ordered.Count ? ordered[index] : null,
        };
    }

    private static int BoundFromLeafIndex(TableReference target, FromClause fromClause, ResolutionContext context)
    {
        var leaves = fromClause.TableReferences.SelectMany(t => FlattenJoins(t)).Select(l => l.Reference).ToList();
        var comparer = context.Catalog.IdentifierComparer;

        switch (target)
        {
            case NamedTableReference named when named.SchemaObject.ServerIdentifier is not { Value.Length: > 0 }:
                return BoundNamedLeafIndex(named, leaves, context);

            case VariableTableReference variable:
                return leaves.FindIndex(l => l is VariableTableReference leaf && comparer.Equals(leaf.Variable.Name, variable.Variable.Name)) is var byVariable and >= 0
                    ? byVariable
                    : TargetNotInFrom;

            default:
                return TargetKindUnmodeled;
        }
    }

    private static int BoundNamedLeafIndex(NamedTableReference named, List<TableReference> leaves, ResolutionContext context)
    {
        var comparer = context.Catalog.IdentifierComparer;
        if (named.SchemaObject.SchemaIdentifier is null)
        {
            var byExposedName = leaves.FindIndex(l => ExposedName(l) is { } exposed && comparer.Equals(exposed, named.SchemaObject.BaseIdentifier.Value));
            if (byExposedName >= 0)
            {
                return byExposedName;
            }
        }

        var targetObject = CatalogObjectName(named, context);
        if (targetObject is null)
        {
            return TargetNotInFrom;
        }

        var byObject = leaves.FindIndex(l => l is NamedTableReference leaf && CatalogObjectName(leaf, context) is { } leafObject && comparer.Equals(leafObject, targetObject));
        return byObject >= 0 ? byObject : TargetNotInFrom;
    }

    private static string? ExposedName(TableReference leaf) => leaf switch
    {
        TableReferenceWithAlias { Alias: { } alias } => alias.Value,
        NamedTableReference named => named.SchemaObject.BaseIdentifier.Value,
        VariableTableReference variable => variable.Variable.Name,
        _ => null,
    };

    private static string? CatalogObjectName(NamedTableReference named, ResolutionContext context) =>
        Common.CteNameHelper.IsCteReference(named.SchemaObject, context.CteRelations)
            ? null
            : context.Catalog.ResolveSynonymName(SchemaObjectNameHelper.Qualify(named.SchemaObject));

    internal static (Dictionary<string, ScopeEntry> ByAlias, List<ScopeEntry> Ordered) ResolveForMerge(
        TableReference target, Identifier? targetAlias, TableReference source, ResolutionContext context)
    {
        var byAlias = new Dictionary<string, ScopeEntry>(context.Catalog.IdentifierComparer);
        var ordered = new List<ScopeEntry>();

        AddResolved(target, context, targetAlias?.Value, byAlias, ordered);
        AddResolved(source, context, aliasOverride: null, byAlias, ordered);

        return (byAlias, ordered);
    }

    private static void AddResolved(
        TableReference tableReference, ResolutionContext context, string? aliasOverride, Dictionary<string, ScopeEntry> byAlias, List<ScopeEntry> ordered)
    {
        foreach (var (leaf, isNullableSide) in FlattenJoins(tableReference))
        {
            var leafContext = context with { OuterScopes = [(byAlias, ordered), .. context.OuterScopes ?? []] };
            var (alias, entry) = TryResolveXmlRowsetMethod(leaf, context, byAlias, ordered) ?? ResolveTableReference(leaf, leafContext, aliasOverride);
            if (isNullableSide)
            {
                entry = entry with { Relation = WithNullableSideColumns(entry.Relation) };
            }

            if (alias is not null)
            {
                if (byAlias.ContainsKey(alias))
                {

                    context.Ledger?.Record(
                        AnalysisPass.Lineage, context.SourcePath, tableReference.StartLine, tableReference.StartColumn,
                        "FROM alias", $"'{alias}' is exposed by more than one table reference in this FROM clause - ambiguous, references to it resolve Unknown");
                    byAlias[alias] = new ScopeEntry(ResolvedRelation.Empty, IsViewLayer: false);
                }
                else
                {
                    byAlias[alias] = entry;
                }
            }

            ordered.Add(entry);
        }
    }

    private static (string? Alias, ScopeEntry Entry)? TryResolveXmlRowsetMethod(
        TableReference leaf, ResolutionContext context, Dictionary<string, ScopeEntry> byAlias, List<ScopeEntry> ordered)
    {
        switch (leaf)
        {
            case VariableMethodCallTableReference variableMethod
                when IsXmlRowsetMethod(variableMethod.MethodName.Value):
                return (variableMethod.Alias?.Value, XmlRowsetEntry(variableMethod.Columns));

            case SchemaObjectFunctionTableReference tvf
                when IsXmlRowsetMethod(tvf.SchemaObject.BaseIdentifier.Value)
                     && tvf.SchemaObject.ServerIdentifier is not { Value.Length: > 0 }
                     && tvf.SchemaObject.Identifiers.Count > 1:
                var target = new ColumnReferenceExpression
                {
                    ColumnType = ColumnType.Regular,
                    MultiPartIdentifier = new MultiPartIdentifier(),
                };
                foreach (var identifier in tvf.SchemaObject.Identifiers.Take(tvf.SchemaObject.Identifiers.Count - 1))
                {
                    target.MultiPartIdentifier.Identifiers.Add(identifier);
                }

                var targetProvenance = ScalarExpressionResolver.ResolveColumnReference(
                    target, byAlias, ordered, context.SourcePath, ledger: null, context.Catalog);
                return ColumnProvenanceAnalysis.TryGetScalarType(targetProvenance) is { Category: SqlTypeCategory.Xml }
                    ? (tvf.Alias?.Value, XmlRowsetEntry(tvf.Columns))
                    : null;

            default:
                return null;
        }
    }

    private static bool IsXmlRowsetMethod(string name) =>
        string.Equals(name, MethodCallTypeResolver.XmlRowsetMethodName, StringComparison.OrdinalIgnoreCase);

    private static ScopeEntry XmlRowsetEntry(IList<Identifier> columns) =>
        new(new ResolvedRelation(QualifiedName: null, [.. columns.Select(c => new ResolvedColumn(c.Value, new ColumnProvenance.Declared(new SqlType(SqlTypeCategory.Xml))))]), IsViewLayer: false);

    private static ResolvedRelation WithNullableSideColumns(ResolvedRelation relation) =>
        relation with
        {
            Columns = [.. relation.Columns.Select(c => c.Provenance is ColumnProvenance.BaseColumn baseColumn
                ? c with { Provenance = baseColumn with { IsNullableSide = true } }
                : c)],
        };

    private static IReadOnlyList<ResolvedColumn> ResolveFlattenedSourceColumns(TableReference source, ResolutionContext context) =>
        [.. FlattenJoins(source).SelectMany(leaf => ResolveTableReference(leaf.Reference, context, aliasOverride: null).Entry.Relation.Columns)];

    private static IEnumerable<(TableReference Reference, bool IsNullableSide)> FlattenJoins(TableReference tableReference, bool ambientNullable = false)
    {
        switch (tableReference)
        {
            case QualifiedJoin qualifiedJoin:
                var (firstNullable, secondNullable) = qualifiedJoin.QualifiedJoinType switch
                {
                    QualifiedJoinType.LeftOuter => (ambientNullable, true),
                    QualifiedJoinType.RightOuter => (true, ambientNullable),
                    QualifiedJoinType.FullOuter => (true, true),
                    _ => (ambientNullable, ambientNullable),
                };

                foreach (var t in FlattenJoins(qualifiedJoin.FirstTableReference, firstNullable))
                {
                    yield return t;
                }

                foreach (var t in FlattenJoins(qualifiedJoin.SecondTableReference, secondNullable))
                {
                    yield return t;
                }

                break;

            case UnqualifiedJoin unqualifiedJoin:
                var secondNullableUnqualified = ambientNullable || unqualifiedJoin.UnqualifiedJoinType == UnqualifiedJoinType.OuterApply;

                foreach (var t in FlattenJoins(unqualifiedJoin.FirstTableReference, ambientNullable))
                {
                    yield return t;
                }

                foreach (var t in FlattenJoins(unqualifiedJoin.SecondTableReference, secondNullableUnqualified))
                {
                    yield return t;
                }

                break;

            case JoinParenthesisTableReference parenthesis:
                foreach (var t in FlattenJoins(parenthesis.Join, ambientNullable))
                {
                    yield return t;
                }

                break;

            default:
                yield return (tableReference, ambientNullable);
                break;
        }
    }

    private static (string? Alias, ScopeEntry Entry) ResolveTableReference(TableReference tableReference, ResolutionContext context, string? aliasOverride) => tableReference switch
    {
        NamedTableReference named => ResolveNamedTableReference(named, context, aliasOverride),
        QueryDerivedTable derived => ResolveDerivedTableReference(derived, context),
        SchemaObjectFunctionTableReference tvf => ResolveTvfTableReference(tvf, context),
        VariableTableReference variableTable => ResolveVariableTableReference(variableTable, context),
        PivotedTableReference pivot => ResolvePivotedTableReference(pivot, context),
        UnpivotedTableReference unpivot => ResolveUnpivotedTableReference(unpivot, context),
        FullTextTableReference fullText => ResolveFullTextTableReference(fullText, context),
        SemanticTableReference semantic => ResolveSemanticTableReference(semantic, context),
        OpenXmlTableReference openXml => ResolveOpenXmlTableReference(openXml, context),
        ChangeTableChangesTableReference ctChanges => ResolveChangeTableReference(ctChanges.Target, isChanges: true, ctChanges.Alias?.Value, context),
        ChangeTableVersionTableReference ctVersion => ResolveChangeTableReference(ctVersion.Target, isChanges: false, ctVersion.Alias?.Value, context),
        AIGenerateChunksTableReference aiChunks => (
            aiChunks.Alias?.Value,
            new ScopeEntry(
                GlobalFunctionRowsets.ResolveAiGenerateChunks(
                    ScalarExpressionResolver.ResolveScalarType(aiChunks.Source, context.OuterScopes ?? [], context.SourcePath, new ScalarExpressionResolver.ScalarTypeContext(null, context.Catalog.TypeAliases, context.Catalog))),
                IsViewLayer: false)),
        PredictTableReference predict => ResolvePredictTableReference(predict, context),
        VectorSearchTableReference vectorSearch => ResolveVectorSearchTableReference(vectorSearch, context),
        InlineDerivedTable inline => ResolveInlineDerivedTable(inline, context),
        OpenJsonTableReference openJson => ResolveOpenJsonTableReference(openJson, context),
        GlobalFunctionTableReference globalFunction when GlobalFunctionRowsets.TryResolve(globalFunction, argument => ScalarExpressionResolver.ResolveScalarType(argument, context.OuterScopes ?? [], context.SourcePath, new ScalarExpressionResolver.ScalarTypeContext(null, context.Catalog.TypeAliases, context.Catalog))) is { } rowset =>
            (globalFunction.Alias?.Value ?? globalFunction.Name.Value, new ScopeEntry(rowset, IsViewLayer: false)),
        _ => ResolveUnsupportedTableReference(tableReference, context),
    };

    private static readonly HashSet<string> SystemDatabaseNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "master", "model", "msdb", "tempdb",
    };

    private static bool IsSystemDatabaseReference(SchemaObjectName schemaObject) =>
        schemaObject.DatabaseIdentifier is { Value.Length: > 0 } db && SystemDatabaseNames.Contains(db.Value);

    private static (string? Alias, ScopeEntry Entry) ResolveNamedTableReference(NamedTableReference named, ResolutionContext context, string? aliasOverride)
    {
        var (catalog, resolvedViews, sourcePath, ledger, cteRelations, procScope, callerScopeByCalleeScope, _) = context;

        if (named.SchemaObject.SchemaIdentifier is null
            && cteRelations is not null
            && cteRelations.TryGetValue(named.SchemaObject.BaseIdentifier.Value, out var cteRelation))
        {
            var cteAlias = Common.SchemaObjectNameHelper.AliasOf(named);
            return (cteAlias, new ScopeEntry(cteRelation, IsViewLayer: false));
        }

        if (named.SchemaObject.ServerIdentifier is { Value.Length: > 0 })
        {
            ledger?.Record(
                AnalysisPass.Lineage, sourcePath, named.StartLine, named.StartColumn,
                FromTableReferenceConstructKind, $"'{SchemaObjectNameHelper.Qualify(named.SchemaObject)}': names a linked server - four-part cross-server table references are not modeled");
            return (Common.SchemaObjectNameHelper.AliasOf(named), new ScopeEntry(ResolvedRelation.Empty, IsViewLayer: false));
        }

        var qualifiedName = catalog.StripSelfReferencingDatabasePrefix(catalog.ResolveSynonymName(SchemaObjectNameHelper.Qualify(named.SchemaObject)));
        var catalogTable = catalog.Find(qualifiedName, procScope);
        ResolvedRelation? view = null;
        var isViewLayer = !ReadsStoredViewRows(named, catalogTable) && resolvedViews.TryGetValue(qualifiedName, out view);

        if (catalogTable is null
            && procScope is not null
            && callerScopeByCalleeScope is not null
            && callerScopeByCalleeScope.TryGetValue(procScope, out var callerScopes))
        {
            catalogTable = TryResolveFromCallerScopes(catalog, qualifiedName, callerScopes);
        }

        var systemCatalogColumns = !isViewLayer && catalogTable is null
            ? SystemCatalogViewRegistry.TryResolve(qualifiedName)
            : null;

        if (!isViewLayer && catalogTable is null && systemCatalogColumns is null)
        {
            var reason = IsSystemDatabaseReference(named.SchemaObject)
                ? $"'{qualifiedName}' references a SQL Server system database - intentionally out of scope (no DDL will ever exist to catalog it)"
                : $"'{qualifiedName}' has no known DDL and is not a resolved view/TVF";
            ledger?.Record(AnalysisPass.Lineage, sourcePath, named.StartLine, named.StartColumn, FromTableReferenceConstructKind, reason);
        }

        ResolvedRelation relation;
        if (isViewLayer)
        {
            relation = view!;
        }
        else if (systemCatalogColumns is not null)
        {
            relation = ToSystemCatalogRelation(systemCatalogColumns, qualifiedName);
        }
        else
        {
            relation = ToResolvedRelation(catalogTable, qualifiedName);
        }

        var alias = named.Alias?.Value ?? aliasOverride ?? SchemaObjectNameHelper.Resolve(named.SchemaObject).Name;
        return (alias, new ScopeEntry(relation, isViewLayer));
    }

    private static bool ReadsStoredViewRows(NamedTableReference named, CatalogTable? table) =>
        table is { Kind: CatalogTableKind.IndexedView }
        && named.TableHints.Any(hint => hint.HintKind == TableHintKind.NoExpand);

    internal static CatalogTable? TryResolveFromCallerScopes(DatabaseCatalog catalog, string qualifiedName, IReadOnlyList<string> callerScopes)
    {
        CatalogTable? resolved = null;
        foreach (var callerScope in callerScopes)
        {
            var candidate = catalog.Find(qualifiedName, callerScope);
            if (candidate is null)
            {
                continue;
            }

            if (resolved is null)
            {
                resolved = candidate;
            }
            else if (!resolved.HasSameShapeAs(candidate))
            {
                return null;
            }
        }

        return resolved;
    }

    private static (string? Alias, ScopeEntry Entry) ResolveDerivedTableReference(QueryDerivedTable derived, ResolutionContext context)
    {
        var (catalog, resolvedViews, sourcePath, ledger, cteRelations, procScope, _, _) = context;

        var innerColumns = QueryExpressionResolver.Resolve(derived.QueryExpression, catalog, resolvedViews, sourcePath, ledger, new QueryResolutionScope(cteRelations, procScope, context.OuterScopes));
        if (derived.Columns.Count > 0)
        {
            if (innerColumns.Count == derived.Columns.Count)
            {
                innerColumns = [.. innerColumns.Zip(derived.Columns, (c, id) => c with { Name = id.Value })];
            }
            else
            {

                ledger?.Record(
                    AnalysisPass.Lineage, sourcePath, derived.StartLine, derived.StartColumn, "derived table column list",
                    $"declares {derived.Columns.Count} column name(s) but its query resolved {innerColumns.Count} - column identity can't be trusted");
                innerColumns = [.. derived.Columns.Select(id => new ResolvedColumn(
                    id.Value, new ColumnProvenance.Unknown("derived table's declared column count does not match its resolved query")))];
            }
        }

        return (derived.Alias?.Value, new ScopeEntry(new ResolvedRelation(QualifiedName: null, innerColumns), IsViewLayer: false));
    }

    private static (string? Alias, ScopeEntry Entry) ResolveTvfTableReference(SchemaObjectFunctionTableReference tvf, ResolutionContext context)
    {
        var (catalog, resolvedViews, sourcePath, ledger, _, _, _, _) = context;

        if (tvf.SchemaObject.ServerIdentifier is { Value.Length: > 0 })
        {
            ledger?.Record(
                AnalysisPass.Lineage, sourcePath, tvf.StartLine, tvf.StartColumn,
                "FROM table-valued function", $"'{SchemaObjectNameHelper.Qualify(tvf.SchemaObject)}': names a linked server - four-part cross-server table references are not modeled");
            return (tvf.Alias?.Value, new ScopeEntry(ResolvedRelation.Empty, IsViewLayer: false));
        }

        if (tvf.SchemaObject.ServerIdentifier is null
            && tvf.SchemaObject.DatabaseIdentifier is null
            && tvf.SchemaObject.SchemaIdentifier is null
            && GlobalFunctionRowsets.TryResolveByName(
                tvf.SchemaObject.BaseIdentifier.Value,
                tvf.Parameters,
                argument => ScalarExpressionResolver.ResolveScalarType(argument, context.OuterScopes ?? [], context.SourcePath, new ScalarExpressionResolver.ScalarTypeContext(null, context.Catalog.TypeAliases, context.Catalog))) is { } builtinRowset)
        {
            return (tvf.Alias?.Value, new ScopeEntry(builtinRowset, IsViewLayer: false));
        }

        var tvfQualifiedName = catalog.StripSelfReferencingDatabasePrefix(catalog.ResolveSynonymName(SchemaObjectNameHelper.Qualify(tvf.SchemaObject)));
        if (!resolvedViews.TryGetValue(tvfQualifiedName, out var tvfRelation))
        {

            var clrTvf = catalog.Find(tvfQualifiedName, scope: null);
            if (clrTvf is { Kind: CatalogTableKind.ClrTableValuedFunction })
            {
                tvfRelation = ToResolvedRelation(clrTvf, tvfQualifiedName);
            }
            else
            {
                ledger?.Record(
                    AnalysisPass.Lineage, sourcePath, tvf.StartLine, tvf.StartColumn,
                    "FROM table-valued function", $"'{tvfQualifiedName}' is not a resolved inline/multi-statement TVF");
                tvfRelation = ResolvedRelation.Empty;
            }
        }

        var tvfAlias = tvf.Alias?.Value ?? SchemaObjectNameHelper.Resolve(tvf.SchemaObject).Name;
        return (tvfAlias, new ScopeEntry(tvfRelation, IsViewLayer: true));
    }

    private static (string? Alias, ScopeEntry Entry) ResolvePivotedTableReference(PivotedTableReference pivot, ResolutionContext context)
    {
        var (catalog, _, sourcePath, ledger, _, _, _, _) = context;
        var innerColumns = ResolveFlattenedSourceColumns(pivot.TableReference, context);

        if (pivot.ValueColumns.Count != 1)
        {
            ledger?.Record(
                AnalysisPass.Lineage, sourcePath, pivot.StartLine, pivot.StartColumn,
                FromTableReferenceConstructKind, "PIVOT with other than exactly one value column is not modeled");
            return (pivot.Alias?.Value, new ScopeEntry(ResolvedRelation.Empty, IsViewLayer: false));
        }

        var valueColumnName = pivot.ValueColumns[0].MultiPartIdentifier.Identifiers[^1].Value;
        var pivotColumnName = pivot.PivotColumn.MultiPartIdentifier.Identifiers[^1].Value;
        var aggregateFunctionName = pivot.AggregateFunctionIdentifier.Identifiers[^1].Value;

        var valueColumn = innerColumns.FirstOrDefault(c => catalog.IdentifierComparer.Equals(c.Name, valueColumnName));
        var aggregateResultType = valueColumn is not null
            ? ResolveAggregateResultType(aggregateFunctionName, ColumnProvenanceAnalysis.TryGetScalarType(valueColumn.Provenance))
            : null;

        var pivotedColumns = new List<ResolvedColumn>();
        foreach (var column in innerColumns)
        {
            if (catalog.IdentifierComparer.Equals(column.Name, valueColumnName)
                || catalog.IdentifierComparer.Equals(column.Name, pivotColumnName))
            {
                continue;
            }

            pivotedColumns.Add(column);
        }

        var valueInputs = valueColumn is not null ? new[] { valueColumn.Provenance } : [];
        foreach (var inColumn in pivot.InColumns)
        {
            pivotedColumns.Add(new ResolvedColumn(
                inColumn.Value,
                new ColumnProvenance.Expression(aggregateResultType, valueInputs, sourcePath, pivot.StartLine)));
        }

        return (pivot.Alias?.Value, new ScopeEntry(new ResolvedRelation(QualifiedName: null, pivotedColumns), IsViewLayer: false));
    }

    private static (string? Alias, ScopeEntry Entry) ResolveUnpivotedTableReference(UnpivotedTableReference unpivot, ResolutionContext context)
    {
        var (catalog, _, sourcePath, ledger, _, _, _, _) = context;
        var innerColumns = ResolveFlattenedSourceColumns(unpivot.TableReference, context);

        var inColumnNames = unpivot.InColumns
            .Select(c => c.MultiPartIdentifier.Identifiers[^1].Value)
            .ToList();
        var inColumnTypes = inColumnNames
            .Select(name => innerColumns.FirstOrDefault(c => catalog.IdentifierComparer.Equals(c.Name, name)))
            .Select(c => c is not null ? ColumnProvenanceAnalysis.TryGetScalarType(c.Provenance) : null)
            .ToList();

        SqlType? valueType = null;
        if (inColumnTypes.Count > 0 && inColumnTypes.All(t => t is not null) && inColumnTypes.Distinct().Count() == 1)
        {
            valueType = inColumnTypes[0];
        }
        else
        {
            ledger?.Record(
                AnalysisPass.Lineage, sourcePath, unpivot.StartLine, unpivot.StartColumn,
                FromTableReferenceConstructKind, "UNPIVOT IN-list columns do not all share one resolved type - the engine itself refuses to compile a genuine mismatch (Msg 8167), and this pass never guesses which type would win");
        }

        var passthroughColumns = innerColumns
            .Where(c => !inColumnNames.Contains(c.Name, catalog.IdentifierComparer))
            .ToList();

        var valueInputs = inColumnTypes.Any(t => t is not null)
            ? innerColumns.Where(c => inColumnNames.Contains(c.Name, catalog.IdentifierComparer)).Select(c => c.Provenance).ToArray()
            : [];

        var unpivotedColumns = new List<ResolvedColumn>(passthroughColumns)
        {
            new(unpivot.ValueColumn.Value, new ColumnProvenance.Expression(valueType, valueInputs, sourcePath, unpivot.StartLine)),
            new(unpivot.PivotColumn.Value, new ColumnProvenance.Expression(new SqlType(SqlTypeCategory.NVarChar, Length: 128), [], sourcePath, unpivot.StartLine)),
        };

        return (unpivot.Alias?.Value, new ScopeEntry(new ResolvedRelation(QualifiedName: null, unpivotedColumns), IsViewLayer: false));
    }

    private static SqlType? ResolveAggregateResultType(string aggregateFunctionName, SqlType? valueType)
    {
        if (BuiltinFunctionTypeResolver.ResolveFixedReturnType(aggregateFunctionName) is { } fixedType)
        {
            return fixedType;
        }

        return BuiltinFunctionTypeResolver.TryGetArgumentTypeIndex(aggregateFunctionName) is null
            ? null
            : BuiltinFunctionTypeResolver.AdjustArgumentTypeFunctionResult(aggregateFunctionName, valueType);
    }

    private static (string? Alias, ScopeEntry Entry) ResolveVariableTableReference(VariableTableReference variableTable, ResolutionContext context)
    {
        var (catalog, _, sourcePath, ledger, _, procScope, _, _) = context;

        var variableName = variableTable.Variable.Name;
        var variableTableCatalog = catalog.Find(variableName, procScope);
        if (variableTableCatalog is null)
        {
            ledger?.Record(
                AnalysisPass.Lineage, sourcePath, variableTable.StartLine, variableTable.StartColumn,
                FromTableReferenceConstructKind, $"table variable '{variableName}' has no known DECLARE/RETURNS in scope");
        }

        var variableTableAlias = variableTable.Alias?.Value ?? variableName;
        return (variableTableAlias, new ScopeEntry(ToResolvedRelation(variableTableCatalog, variableName), IsViewLayer: false));
    }

    private static (string? Alias, ScopeEntry Entry) ResolveFullTextTableReference(FullTextTableReference fullText, ResolutionContext context)
    {
        var catalog = context.Catalog;
        var qualifiedName = catalog.ResolveSynonymName(SchemaObjectNameHelper.Qualify(fullText.TableName));
        var table = catalog.Find(qualifiedName, context.ProcScope);
        var keyType = table?.FullTextKeyColumnName is { } keyColumnName
            ? table.FindColumn(keyColumnName, catalog.IdentifierComparer)?.Type
            : null;

        ColumnProvenance keyProvenance;
        if (keyType is null)
        {
            const string reason = "the full-text key column type of the searched table is not known to the catalog";
            context.Ledger?.Record(
                AnalysisPass.Lineage, context.SourcePath, fullText.StartLine, fullText.StartColumn,
                FromTableReferenceConstructKind, $"'{qualifiedName}': {fullText.FullTextFunctionType} KEY column left unresolved - {reason}");
            keyProvenance = new ColumnProvenance.Unknown(reason);
        }
        else
        {
            keyProvenance = new ColumnProvenance.Declared(keyType);
        }

        var columns = new List<ResolvedColumn>
        {
            new("KEY", keyProvenance),
            new("RANK", new ColumnProvenance.Declared(new SqlType(SqlTypeCategory.Int))),
        };
        return (fullText.Alias?.Value, new ScopeEntry(new ResolvedRelation(QualifiedName: null, columns), IsViewLayer: false));
    }

    private static (string? Alias, ScopeEntry Entry) ResolveSemanticTableReference(SemanticTableReference semantic, ResolutionContext context)
    {
        var catalog = context.Catalog;
        var qualifiedName = catalog.ResolveSynonymName(SchemaObjectNameHelper.Qualify(semantic.TableName));
        var table = catalog.Find(qualifiedName, context.ProcScope);
        var keyType = (table?.FullTextKeyColumnName is { } keyColumnName
            ? table.FindColumn(keyColumnName, catalog.IdentifierComparer)?.Type
            : null) ?? new SqlType(SqlTypeCategory.BigInt);
        var intType = new SqlType(SqlTypeCategory.Int);
        var realType = new SqlType(SqlTypeCategory.Real);
        var phraseType = new SqlType(SqlTypeCategory.NVarChar, Length: 4000);

        List<ResolvedColumn> columns = semantic.SemanticFunctionType switch
        {
            SemanticFunctionType.SemanticKeyPhraseTable =>
            [
                new("column_id", new ColumnProvenance.Declared(intType)),
                new("document_key", new ColumnProvenance.Declared(keyType)),
                new("keyphrase", new ColumnProvenance.Declared(phraseType)),
                new("score", new ColumnProvenance.Declared(realType)),
            ],
            SemanticFunctionType.SemanticSimilarityTable =>
            [
                new("source_column_id", new ColumnProvenance.Declared(intType)),
                new("matched_column_id", new ColumnProvenance.Declared(intType)),
                new("matched_document_key", new ColumnProvenance.Declared(keyType)),
                new("score", new ColumnProvenance.Declared(realType)),
            ],
            _ =>
            [
                new("source_column_id", new ColumnProvenance.Declared(intType)),
                new("matched_column_id", new ColumnProvenance.Declared(intType)),
                new("source_document_key", new ColumnProvenance.Declared(keyType)),
                new("matched_document_key", new ColumnProvenance.Declared(keyType)),
                new("keyphrase", new ColumnProvenance.Declared(phraseType)),
                new("score", new ColumnProvenance.Declared(realType)),
            ],
        };

        return (semantic.Alias?.Value, new ScopeEntry(new ResolvedRelation(QualifiedName: null, columns), IsViewLayer: false));
    }

    private static (string? Alias, ScopeEntry Entry) ResolvePredictTableReference(PredictTableReference predict, ResolutionContext context)
    {
        var extra = predict.SchemaDeclarationItems
            .Where(item => item.ColumnDefinition?.ColumnIdentifier is not null)
            .Select(item => new ResolvedColumn(
                item.ColumnDefinition.ColumnIdentifier.Value,
                SqlTypeReferenceResolver.Resolve(item.ColumnDefinition.DataType, columnCollation: null, context.Catalog.TypeAliases) is { } declared
                    ? new ColumnProvenance.Declared(declared)
                    : new ColumnProvenance.Unknown("PREDICT WITH column type could not be resolved")));
        return ResolveAugmentedTableReference(predict.DataSource, extra, predict.Alias?.Value, context);
    }

    private static (string? Alias, ScopeEntry Entry) ResolveVectorSearchTableReference(VectorSearchTableReference vectorSearch, ResolutionContext context) =>
        ResolveAugmentedTableReference(
            vectorSearch.Table,
            [new("distance", new ColumnProvenance.Declared(new SqlType(SqlTypeCategory.Float)))],
            vectorSearch.Alias?.Value,
            context);

    private static (string? Alias, ScopeEntry Entry) ResolveAugmentedTableReference(
        TableReference? source, IEnumerable<ResolvedColumn> extraColumns, string? alias, ResolutionContext context)
    {
        var columns = source is null
            ? new List<ResolvedColumn>()
            : [.. ResolveTableReference(source, context, aliasOverride: null).Entry.Relation.Columns];
        columns.AddRange(extraColumns);
        return (alias, new ScopeEntry(new ResolvedRelation(QualifiedName: null, columns), IsViewLayer: false));
    }

    private static (string? Alias, ScopeEntry Entry) ResolveChangeTableReference(
        SchemaObjectName target, bool isChanges, string? alias, ResolutionContext context)
    {
        var columns = new List<ResolvedColumn>
        {
            new("SYS_CHANGE_VERSION", new ColumnProvenance.Declared(new SqlType(SqlTypeCategory.BigInt))),
        };
        if (isChanges)
        {
            columns.Add(new("SYS_CHANGE_CREATION_VERSION", new ColumnProvenance.Declared(new SqlType(SqlTypeCategory.BigInt))));
            columns.Add(new("SYS_CHANGE_OPERATION", new ColumnProvenance.Declared(new SqlType(SqlTypeCategory.NChar, Length: 1))));
            columns.Add(new("SYS_CHANGE_COLUMNS", new ColumnProvenance.Declared(new SqlType(SqlTypeCategory.VarBinary, Length: 4100))));
        }

        columns.Add(new("SYS_CHANGE_CONTEXT", new ColumnProvenance.Declared(new SqlType(SqlTypeCategory.VarBinary, Length: 128))));

        var qualifiedTarget = context.Catalog.StripSelfReferencingDatabasePrefix(context.Catalog.ResolveSynonymName(SchemaObjectNameHelper.Qualify(target)));
        if (context.Catalog.Find(qualifiedTarget) is { } table
            && table.Indexes.FirstOrDefault(i => i.Kind == CatalogIndexKind.PrimaryKey) is { } pk)
        {
            foreach (var keyCol in pk.KeyColumns)
            {
                if (table.FindColumn(keyCol, context.Catalog.IdentifierComparer) is { Type: { } colType } catalogCol)
                {
                    columns.Add(new(catalogCol.Name, new ColumnProvenance.Declared(colType, qualifiedTarget)));
                }
            }
        }

        return (alias, new ScopeEntry(new ResolvedRelation(QualifiedName: null, columns), IsViewLayer: false));
    }

    private static (string? Alias, ScopeEntry Entry) ResolveOpenXmlTableReference(OpenXmlTableReference openXml, ResolutionContext context)
    {
        var (catalog, _, sourcePath, ledger, _, procScope, _, _) = context;

        if (openXml.TableName is { } schemaTable)
        {
            var tableName = catalog.StripSelfReferencingDatabasePrefix(catalog.ResolveSynonymName(SchemaObjectNameHelper.Qualify(schemaTable)));
            var table = catalog.Find(tableName, procScope);
            if (table is null)
            {
                ledger?.Record(
                    AnalysisPass.Lineage, sourcePath, openXml.StartLine, openXml.StartColumn,
                    FromTableReferenceConstructKind, $"OPENXML schema table '{tableName}' has no known DDL");
            }

            return (openXml.Alias?.Value, new ScopeEntry(ToResolvedRelation(table, tableName), IsViewLayer: false));
        }

        var columns = openXml.SchemaDeclarationItems
            .Where(item => item.ColumnDefinition?.ColumnIdentifier is not null)
            .Select(item => new ResolvedColumn(
                item.ColumnDefinition.ColumnIdentifier.Value,
                new ColumnProvenance.Declared(SqlTypeReferenceResolver.Resolve(item.ColumnDefinition.DataType, columnCollation: null, catalog.TypeAliases) is { } declared
                    ? declared
                    : new SqlType(SqlTypeCategory.SqlVariant))))
            .ToList();
        return (openXml.Alias?.Value, new ScopeEntry(new ResolvedRelation(QualifiedName: null, columns), IsViewLayer: false));
    }

    private static (string? Alias, ScopeEntry Entry) ResolveOpenJsonTableReference(OpenJsonTableReference openJson, ResolutionContext context)
    {
        var typeAliases = context.Catalog.TypeAliases;
        List<ResolvedColumn> columns = openJson.SchemaDeclarationItems.Count == 0
            ? GlobalFunctionRowsets.OpenJsonDefaultColumns()
            : [.. openJson.SchemaDeclarationItems
                .Where(item => item.ColumnDefinition?.ColumnIdentifier is not null)
                .Select(item => new ResolvedColumn(
                    item.ColumnDefinition.ColumnIdentifier.Value,
                    new ColumnProvenance.Declared(
                        item.AsJson
                            ? new SqlType(SqlTypeCategory.NVarChar, IsMax: true)
                            : SqlTypeReferenceResolver.Resolve(item.ColumnDefinition.DataType, columnCollation: null, typeAliases) ?? new SqlType(SqlTypeCategory.SqlVariant))))];
        return (openJson.Alias?.Value, new ScopeEntry(new ResolvedRelation(QualifiedName: null, columns), IsViewLayer: false));
    }

    private static (string? Alias, ScopeEntry Entry) ResolveInlineDerivedTable(InlineDerivedTable inline, ResolutionContext context)
    {
        var typeContext = new ScalarExpressionResolver.ScalarTypeContext(
            Ledger: null, context.Catalog.TypeAliases, context.Catalog);
        var scopeChain = context.OuterScopes ?? [];
        var columns = new List<ResolvedColumn>(inline.Columns.Count);
        for (var index = 0; index < inline.Columns.Count; index++)
        {
            var mergedType = ResolveInlineValuesColumnType(
                inline.RowValues, index, scopeChain, context.SourcePath, typeContext, context.Catalog.DefaultCollation);
            columns.Add(new ResolvedColumn(
                inline.Columns[index].Value,
                mergedType is not null
                    ? new ColumnProvenance.Declared(mergedType)
                    : new ColumnProvenance.Unknown("VALUES column without a uniform literal type")));
        }

        return (inline.Alias?.Value, new ScopeEntry(new ResolvedRelation(QualifiedName: null, columns), IsViewLayer: false));
    }

    private static SqlType? ResolveInlineValuesColumnType(
        IList<RowValue> rows,
        int columnIndex,
        IReadOnlyList<(IReadOnlyDictionary<string, ScopeEntry> ByAlias, IReadOnlyList<ScopeEntry> Ordered)> scopeChain,
        string sourcePath,
        ScalarExpressionResolver.ScalarTypeContext typeContext,
        Collation? defaultCollation)
    {
        if (rows.Count == 0)
        {
            return null;
        }

        var branches = new List<(ScalarExpression Expression, SqlType? Type)>(rows.Count);
        var allNullLiterals = true;
        foreach (var row in rows)
        {
            if (columnIndex >= row.ColumnValues.Count)
            {
                return null;
            }

            var cell = row.ColumnValues[columnIndex];
            if (cell is NullLiteral)
            {
                continue;
            }

            allNullLiterals = false;
            var cellType = ScalarExpressionResolver.ResolveScalarType(cell, scopeChain, sourcePath, typeContext);
            if (cellType is null)
            {
                return null;
            }

            branches.Add((cell, cellType));
        }

        if (allNullLiterals)
        {
            return new SqlType(SqlTypeCategory.Int);
        }

        var merged = ExpressionTypeInferencer.MergeBranchTypes(branches);
        if (merged is { IsStringFamily: true, Collation: null } && defaultCollation is not null)
        {
            merged = merged with { Collation = defaultCollation with { Source = CollationSource.CoercibleDefault } };
        }

        return merged;
    }

    private static (string? Alias, ScopeEntry Entry) ResolveUnsupportedTableReference(TableReference tableReference, ResolutionContext context)
    {
        var (_, _, sourcePath, ledger, _, _, _, _) = context;

        ledger?.Record(
            AnalysisPass.Lineage, sourcePath, tableReference.StartLine, tableReference.StartColumn,
            FromTableReferenceConstructKind, $"unsupported table reference kind '{tableReference.GetType().Name}' (OPENQUERY/OPENROWSET/table-valued function/etc.)");
        return ((tableReference as TableReferenceWithAlias)?.Alias?.Value, new ScopeEntry(ResolvedRelation.Empty, IsViewLayer: false));
    }

    internal static ResolvedRelation ToResolvedRelation(CatalogTable? table, string qualifiedName)
    {
        if (table is null)
        {

            return new ResolvedRelation(qualifiedName, []);
        }

        return new ResolvedRelation(qualifiedName, [.. table.Columns.Select(c => new ResolvedColumn(
            c.Name,
            c.Type is { } type
                ? new ColumnProvenance.BaseColumn(qualifiedName, c.Name, type)
                : new ColumnProvenance.Unknown($"column {c.Name} has an unresolved declared type")))]);
    }

    private static ResolvedRelation ToSystemCatalogRelation(IReadOnlyList<(string Name, SqlType Type)> columns, string qualifiedName) =>
        new(qualifiedName, [.. columns.Select(c => new ResolvedColumn(c.Name, new ColumnProvenance.BaseColumn(qualifiedName, c.Name, c.Type)))]);

    internal static ResolvedRelation ToPseudoTableRelation(CatalogTable? table, string qualifiedName)
    {
        if (table is null)
        {
            return new ResolvedRelation(qualifiedName, []);
        }

        return new ResolvedRelation(qualifiedName, [.. table.Columns.Select(c => new ResolvedColumn(
            c.Name,
            c.Type is { } type
                ? new ColumnProvenance.Declared(type, qualifiedName)
                : new ColumnProvenance.Unknown($"column {c.Name} has an unresolved declared type")))]);
    }

    internal static ResolvedRelation ToPseudoTableRelation(ResolvedRelation viewRelation, string qualifiedName) =>
        new(qualifiedName, [.. viewRelation.Columns.Select(c => c.Provenance switch
        {
            ColumnProvenance.BaseColumn { Type: { } type } => c with { Provenance = new ColumnProvenance.Declared(type, qualifiedName) },
            ColumnProvenance.BaseColumn => c with { Provenance = new ColumnProvenance.Unknown("pseudo-table column type could not be resolved") },
            _ => c,
        })]);
}
