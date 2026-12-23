using System.Globalization;
using Microsoft.SqlServer.TransactSql.ScriptDom;
using SilentScan.Core.Catalog;
using SilentScan.Core.Common;
using SilentScan.Core.Optimizer.Cardinality;
using SilentScan.Core.Optimizer.Cascades;
using SilentScan.Core.Optimizer.Ir;
using SilentScan.Core.Parsing;
using SilentScan.Core.TypeInference;

namespace SilentScan.Core.Optimizer.Algebrizer;

public static partial class SqlAlgebrizer
{
    private const string ValueColumn = "value";

    internal const int MaxExpansionDepth = 12;

    internal sealed record RecursiveCteInfo(
        string SpoolName,
        List<ColRefId> SpoolCols,
        List<string> ColumnNames);

    internal sealed class BindScope
    {
        private readonly Dictionary<string, Dictionary<string, ColRefId>> _byAlias = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, ColRefId?> _unqualified = new(StringComparer.OrdinalIgnoreCase);
        private readonly List<ColRefId> _orderedCols = [];
        private readonly List<(string Alias, string ColName, ColRefId ColRef)> _orderedAliasCols = [];

        public BindScope? Parent { get; }

        public BindScope(BindScope? parent = null)
        {
            Parent = parent;
        }

        public void AddColumn(string alias, string colName, ColRefId colRef)
        {
            if (!_byAlias.TryGetValue(alias, out var aliasMap))
            {
                aliasMap = new Dictionary<string, ColRefId>(StringComparer.OrdinalIgnoreCase);
                _byAlias[alias] = aliasMap;
            }

            aliasMap[colName] = colRef;
            _orderedCols.Add(colRef);
            _orderedAliasCols.Add((alias, colName, colRef));

            if (_unqualified.ContainsKey(colName))
            {
                _unqualified[colName] = null;
            }
            else
            {
                _unqualified[colName] = colRef;
            }
        }

        public void MergeFrom(BindScope child)
        {
            foreach (var (alias, colName, colRef) in child._orderedAliasCols)
            {
                AddColumn(alias, colName, colRef);
            }
        }

        public List<ColRefId> AllLocalCols() => [.. _orderedCols];

        public List<(string ColName, ColRefId ColRef)> AllAliasColumns(string? aliasFilter = null)
        {
            var result = new List<(string, ColRefId)>(_orderedAliasCols.Count);
            foreach (var (alias, colName, colRef) in _orderedAliasCols)
            {
                if (aliasFilter is null || string.Equals(alias, aliasFilter, StringComparison.OrdinalIgnoreCase))
                {
                    result.Add((colName, colRef));
                }
            }

            return result;
        }

        public bool TryResolve(ColumnReferenceExpression colExpr, out ColRefId colRef)
        {
            var ids = colExpr.MultiPartIdentifier?.Identifiers;
            if (ids is null || ids.Count == 0)
            {
                colRef = default;
                return false;
            }

            var colName = ids[^1].Value;
            if (ids.Count >= 2)
            {
                var qualifier = ids[^2].Value;
                if (_byAlias.TryGetValue(qualifier, out var aliasMap) && aliasMap.TryGetValue(colName, out colRef))
                {
                    return true;
                }
            }
            else if (_unqualified.TryGetValue(colName, out var found))
            {
                if (found.HasValue)
                {
                    colRef = found.Value;
                    return true;
                }

                colRef = default;
                return false;
            }

            if (Parent is not null)
            {
                return Parent.TryResolve(colExpr, out colRef);
            }

            colRef = default;
            return false;
        }
    }

    internal sealed class AlgebrizerContext
    {
        private readonly Stack<Dictionary<string, ScalarOp>> _paramBindings = new();

        public DatabaseCatalog Catalog { get; }
        public ColRefTable ColRefs { get; } = new();
        public Dictionary<string, CommonTableExpression> Ctes { get; } = new(StringComparer.OrdinalIgnoreCase);
        public HashSet<string> ActiveCtes { get; } = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, RecursiveCteInfo> ActiveRecursiveCtes { get; } = new(StringComparer.OrdinalIgnoreCase);
        public HashSet<string> ActiveViews { get; } = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, HashSet<string>> ReferencedColsByQualifier { get; } = new(StringComparer.OrdinalIgnoreCase);
        public HashSet<string> UnqualifiedReferencedCols { get; } = new(StringComparer.OrdinalIgnoreCase);
        public HashSet<string> CatalogColumnNames { get; } = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<FunctionCall, ColRefId> WindowOutputs { get; } = new(ReferenceEqualityComparer.Instance);
        public int Depth { get; set; }

        public TSqlFragment? RootFragment { get; }

        public string? ModuleName { get; init; }

        public AlgebrizerContext(DatabaseCatalog catalog, TSqlFragment? rootFragment = null)
        {
            Catalog = catalog;
            RootFragment = rootFragment;
            if (rootFragment is not null)
            {
                var colCollector = new ColumnRefCollector(ReferencedColsByQualifier, UnqualifiedReferencedCols);
                rootFragment.Accept(colCollector);
            }
        }

        private sealed class ColumnRefCollector(
            Dictionary<string, HashSet<string>> byQualifier,
            HashSet<string> unqualified) : TSqlFragmentVisitor
        {
            public override void ExplicitVisit(ColumnReferenceExpression node)
            {
                var ids = node.MultiPartIdentifier?.Identifiers;
                if (ids is null || ids.Count == 0)
                {
                    return;
                }

                var colName = ids[^1].Value;
                if (ids.Count >= 2)
                {
                    var qual = ids[^2].Value;
                    if (!byQualifier.TryGetValue(qual, out var set))
                    {
                        set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                        byQualifier[qual] = set;
                    }

                    set.Add(colName);
                }
                else
                {
                    unqualified.Add(colName);
                }
            }
        }

        public void PushParamBindings(Dictionary<string, ScalarOp> bindings) => _paramBindings.Push(bindings);

        public void PopParamBindings()
        {
            if (_paramBindings.Count > 0)
            {
                _paramBindings.Pop();
            }
        }

        public bool TryResolveParam(string name, out ScalarOp value)
        {
            foreach (var frame in _paramBindings)
            {
                if (frame.TryGetValue(name, out value!))
                {
                    return true;
                }
            }

            value = null!;
            return false;
        }
    }

    public static BoundQuery Bind(TSqlStatement statement, DatabaseCatalog catalog, string? moduleName = null)
    {
        ArgumentNullException.ThrowIfNull(statement);
        ArgumentNullException.ThrowIfNull(catalog);

        var ctx = new AlgebrizerContext(catalog, statement) { ModuleName = moduleName };
        var hints = new List<OptimizerHint>();
        RelOp root = statement switch
        {
            SelectStatement select => BindSelect(select, ctx, hints),
            InsertStatement { InsertSpecification.InsertSource: SelectInsertSource selSource } insert =>
                BindWithCtes(insert.WithCtesAndXmlNamespaces, selSource.Select, ctx, null, out _),
            UpdateStatement update => BindUpdateOrDelete(
                update.WithCtesAndXmlNamespaces,
                new DmlClauses(update.UpdateSpecification.FromClause, update.UpdateSpecification.Target, update.UpdateSpecification.WhereClause, update.UpdateSpecification.TopRowFilter, update.UpdateSpecification.SetClauses),
                update.OptimizerHints,
                ctx,
                hints),
            DeleteStatement delete => BindUpdateOrDelete(
                delete.WithCtesAndXmlNamespaces,
                new DmlClauses(delete.DeleteSpecification.FromClause, delete.DeleteSpecification.Target, delete.DeleteSpecification.WhereClause, delete.DeleteSpecification.TopRowFilter, null),
                delete.OptimizerHints,
                ctx,
                hints),
            MergeStatement merge => MergeAndApplyAlgebrizer.BindMerge(merge, ctx),
            _ => new RelUnmodeled($"Statement '{statement.GetType().Name}' is outside algebrizer scope."),
        };

        ctx.ColRefs.JoinOrderForced = ForcesJoinOrder(hints);
        CheckTargetHints(statement, ctx.ColRefs);
        CheckDataChangeSetOptions(statement, ctx);
        return new BoundQuery(root, ctx.ColRefs, hints) { Target = DmlTarget.From(statement, catalog) };
    }

    public static BoundQuery Bind(SelectStatement statement, DatabaseCatalog catalog, string? moduleName = null)
    {
        ArgumentNullException.ThrowIfNull(statement);
        ArgumentNullException.ThrowIfNull(catalog);

        var ctx = new AlgebrizerContext(catalog, statement) { ModuleName = moduleName };
        var hints = new List<OptimizerHint>();
        var root = BindSelect(statement, ctx, hints);
        ctx.ColRefs.JoinOrderForced = ForcesJoinOrder(hints);
        return new BoundQuery(root, ctx.ColRefs, hints);
    }

    private static bool ForcesJoinOrder(List<OptimizerHint> hints) =>
        hints.Exists(hint => hint.HintKind == OptimizerHintKind.ForceOrder);

    public static ScalarOp BindStandaloneFilter(
        BooleanExpression boolExpr,
        IReadOnlyDictionary<string, ColRefId> columnMap,
        ColRefTable colRefs)
    {
        ArgumentNullException.ThrowIfNull(boolExpr);
        ArgumentNullException.ThrowIfNull(columnMap);
        ArgumentNullException.ThrowIfNull(colRefs);

        var scope = new BindScope();
        foreach (var (colName, colRef) in columnMap)
        {
            scope.AddColumn("t", colName, colRef);
        }

        var dummyCatalog = new DatabaseCatalog();
        var ctx = new AlgebrizerContext(dummyCatalog);
        return BindScalarWithColTable(boolExpr, ctx, scope, colRefs);
    }

    public static ScalarOp BindStandaloneFilter(
        BooleanExpression boolExpr,
        IEnumerable<(string Alias, string Column, ColRefId ColRef)> columnBindings,
        ColRefTable colRefs,
        DatabaseCatalog? catalog = null)
    {
        ArgumentNullException.ThrowIfNull(boolExpr);
        ArgumentNullException.ThrowIfNull(columnBindings);
        ArgumentNullException.ThrowIfNull(colRefs);

        var scope = new BindScope();
        foreach (var (alias, colName, colRef) in columnBindings)
        {
            scope.AddColumn(alias, colName, colRef);
        }

        var ctx = new AlgebrizerContext(catalog ?? new DatabaseCatalog());
        return BindScalarWithColTable(boolExpr, ctx, scope, colRefs);
    }

    private static RelOp BindSelect(SelectStatement select, AlgebrizerContext ctx, List<OptimizerHint> hints)
    {
        if (select.OptimizerHints is { Count: > 0 })
        {
            hints.AddRange(select.OptimizerHints);
        }

        return BindWithCtes(select.WithCtesAndXmlNamespaces, select.QueryExpression, ctx, null, out _);
    }

    internal static RelOp BindWithCtes(
        WithCtesAndXmlNamespaces? withClause,
        QueryExpression queryExpr,
        AlgebrizerContext ctx,
        BindScope? parentScope,
        out BindScope outputScope)
    {
        var savedCtes = new Dictionary<string, CommonTableExpression>(ctx.Ctes, StringComparer.OrdinalIgnoreCase);
        if (withClause?.CommonTableExpressions is { Count: > 0 } ctes)
        {
            foreach (var cte in ctes)
            {
                ctx.Ctes[cte.ExpressionName.Value] = cte;
            }
        }

        try
        {
            return BindQueryExpression(queryExpr, ctx, parentScope, out outputScope);
        }
        finally
        {
            ctx.Ctes.Clear();
            foreach (var kv in savedCtes)
            {
                ctx.Ctes[kv.Key] = kv.Value;
            }
        }
    }

    internal static RelOp BindQueryExpression(
        QueryExpression queryExpr,
        AlgebrizerContext ctx,
        BindScope? parentScope,
        out BindScope outputScope)
    {
        switch (queryExpr)
        {
            case QueryParenthesisExpression paren:
                var inner = BindQueryExpression(paren.QueryExpression, ctx, parentScope, out outputScope);
                if (paren.OrderByClause is not null)
                {
                    inner = BindOrderBy(inner, paren.OrderByClause, outputScope, outputScope, outputScope.AllLocalCols(), ctx);
                }

                return inner;

            case QuerySpecification spec:
                return BindQuerySpecification(spec, ctx, parentScope, out outputScope);

            case BinaryQueryExpression bin:
                return BindBinaryQuery(bin, ctx, parentScope, out outputScope);

            default:
                outputScope = new BindScope(parentScope);
                return new RelUnmodeled($"Unsupported QueryExpression '{queryExpr.GetType().Name}'.");
        }
    }

    private static RelOp BindQuerySpecification(
        QuerySpecification spec,
        AlgebrizerContext ctx,
        BindScope? parentScope,
        out BindScope outputScope)
    {
        var scope = new BindScope(parentScope);
        RelOp current;

        if (spec.FromClause is { TableReferences.Count: > 0 })
        {
            current = BindTableReference(spec.FromClause.TableReferences[0], ctx, scope, out var firstScope);
            scope.MergeFrom(firstScope);
            for (var i = 1; i < spec.FromClause.TableReferences.Count; i++)
            {
                var right = BindTableReference(spec.FromClause.TableReferences[i], ctx, scope, out var rightScope);
                scope.MergeFrom(rightScope);
                current = new RelJoin(current, right, JoinKind.Inner, EquatableList<JoinColPredicate>.Empty);
            }
        }
        else
        {
            current = new RelConstTableGet(1, EquatableList<ColRefId>.Empty);
        }

        if (spec.WhereClause?.SearchCondition is { } whereExpr)
        {
            var pred = BindScalar(whereExpr, ctx, scope);
            current = new RelSelect(current, pred);
        }

        var hasAggregates = ContainsAggregates(spec.SelectElements) || spec.HavingClause is not null;
        if (spec.GroupByClause is not null || hasAggregates)
        {
            var groupByCols = new List<ColRefId>();
            var hasGroupingSets = false;
            var preAssigns = new List<ProjectAssignment>();
            if (spec.GroupByClause is not null)
            {
                var seenGb = new HashSet<ColRefId>();
                foreach (var gs in spec.GroupByClause.GroupingSpecifications)
                {
                    BindGroupingSpecification(gs, ctx, scope, groupByCols, seenGb, preAssigns, ref hasGroupingSets);
                }
            }

            if (preAssigns.Count > 0)
            {
                var preCols = new List<ColRefId>(scope.AllLocalCols());
                foreach (var pa in preAssigns)
                {
                    preCols.Add(pa.OutputCol);
                }

                current = new RelProject(current, EquatableList.From(preCols), EquatableList.From(preAssigns));
            }

            var distinctAggCols = CollectDistinctAggregateCols(spec.SelectElements, ctx, scope);
            var aggInputCols = CollectAggregateInputCols(spec.SelectElements, spec.HavingClause?.SearchCondition, ctx, scope);
            var aggregates = CollectAggregates(spec, ctx, scope);
            var gbOutputs = new List<ColRefId>(groupByCols);
            var aggOutCol = ctx.ColRefs.AllocateComputed("agg", null, true);
            if (hasAggregates)
            {
                gbOutputs.Add(aggOutCol);
            }

            current = new RelGroupBy(
                current,
                EquatableList.From(groupByCols),
                EquatableList.From(gbOutputs),
                hasAggregates,
                hasGroupingSets,
                distinctAggCols.Count > 0 ? EquatableList.From(distinctAggCols) : null,
                aggInputCols.Count > 0 ? EquatableList.From(aggInputCols) : null,
                HasMinMaxOrDistinctAggregate(spec.SelectElements, spec.HavingClause?.SearchCondition),
                AllAggregatesInvariantToDuplicates(spec.SelectElements, spec.HavingClause?.SearchCondition),
                hasGroupingSets ? TryResolveGroupingSets(spec.GroupByClause!, ctx, scope) : null,
                HasMinMaxOverStringOrBinary(spec.SelectElements, spec.HavingClause?.SearchCondition, ctx, scope),
                aggregates)
            {
                EmptyGroupingList = spec.GroupByClause is not null && groupByCols.Count == 0 && !hasGroupingSets,
            };

            if (spec.HavingClause?.SearchCondition is { } havingExpr)
            {
                var havingPred = BindScalar(havingExpr, ctx, scope);
                current = new RelSelect(current, havingPred);
            }
        }

        var windowExprs = CollectWindowFunctions(spec.SelectElements);
        var allocatedWinCols = new List<ColRefId>();
        foreach (var winCall in windowExprs)
        {
            var preWinAssigns = new List<ProjectAssignment>();
            var partCols = new List<ColRefId>();
            var window = ResolveWindow(winCall.OverClause, spec.WindowClause);
            if (window.Partitions is { Count: > 0 } partitions)
            {
                foreach (var partExpr in partitions)
                {
                    var boundPart = BindScalar(partExpr, ctx, scope);
                    if (boundPart is ScaColRef partCol)
                    {
                        partCols.Add(partCol.ColRef);
                    }
                    else if (boundPart is not ScaUnsupported)
                    {
                        var partType = ScalarTypeBinder.InferType(boundPart, ctx.ColRefs, ctx.Catalog);
                        var compPart = ctx.ColRefs.AllocateComputed($"wpart{preWinAssigns.Count}", partType, isNullable: true, boundPart);
                        preWinAssigns.Add(new ProjectAssignment(compPart, boundPart));
                        partCols.Add(compPart);
                    }
                }
            }

            var winOrder = new List<ColRefSortKey>();
            if (window.Order is { OrderByElements.Count: > 0 } winOrderBy)
            {
                foreach (var elem in winOrderBy.OrderByElements)
                {
                    var desc = elem.SortOrder == SortOrder.Descending;
                    var boundOrd = BindScalar(elem.Expression, ctx, scope);
                    if (boundOrd is ScaColRef ordCol)
                    {
                        winOrder.Add(new ColRefSortKey(ordCol.ColRef, desc));
                    }
                    else if (boundOrd is not ScaUnsupported)
                    {
                        var ordType = ScalarTypeBinder.InferType(boundOrd, ctx.ColRefs, ctx.Catalog);
                        var compOrd = ctx.ColRefs.AllocateComputed($"word{preWinAssigns.Count}", ordType, isNullable: true, boundOrd);
                        preWinAssigns.Add(new ProjectAssignment(compOrd, boundOrd));
                        winOrder.Add(new ColRefSortKey(compOrd, desc));
                    }
                }
            }

            if (preWinAssigns.Count > 0)
            {
                var preCols = new List<ColRefId>(scope.AllLocalCols());
                preCols.AddRange(allocatedWinCols);
                preCols.AddRange(preWinAssigns.Select(a => a.OutputCol));
                current = new RelProject(current, EquatableList.From(preCols), EquatableList.From(preWinAssigns));
            }

            var winType = InferWindowOutputType(winCall, ctx, scope);
            var isRanking = IsRankingWindowFunction(winCall.FunctionName.Value);
            var winOutCol = ctx.ColRefs.AllocateComputed(winCall.FunctionName.Value, winType, !isRanking);
            ctx.WindowOutputs[winCall] = winOutCol;
            if (AggregateCallCheck.IsSequenceFunction(winCall.FunctionName.Value) || AggregateKinds.Of(winCall.FunctionName.Value) is not null)
            {
                ctx.ColRefs.SetWindowCall(winOutCol, BindAggregateCall(winCall, ctx, scope, window, spec.WindowClause));
            }

            allocatedWinCols.Add(winOutCol);

            var winAggInputs = ColRefSet.Empty;
            foreach (var winParam in winCall.Parameters)
            {
                var boundParam = BindScalar(winParam, ctx, scope);
                winAggInputs = winAggInputs.Union(boundParam.UsedColRefs());
            }

            var outList = new List<ColRefId>(scope.AllLocalCols());
            outList.AddRange(allocatedWinCols);
            var hasFrame = window.Frame is not null;
            var isRowNumber = winCall.FunctionName.Value.Equals("ROW_NUMBER", StringComparison.OrdinalIgnoreCase);
            current = new RelSequenceProject(
                current,
                EquatableList.From(partCols),
                EquatableList.From(winOrder),
                EquatableList.From(outList),
                IsWindowAggregate: !isRanking,
                HasFramingClause: hasFrame,
                IsRowNumber: isRowNumber,
                AggInputCols: winAggInputs.IsEmpty ? null : EquatableList.From(winAggInputs.ToList()),
                RequiresRowMode: IsMinMaxOverStringOrBinary(winCall, ctx, scope) || RunsOnlyInRowMode(winCall, window.Order, window.Frame),
                IsRangeFrame: window.Frame is null
                    ? window.Order is { OrderByElements.Count: > 0 } && SpoolsUnderTheDefaultFrame(winCall.FunctionName.Value)
                    : window.Frame.WindowFrameType == WindowFrameType.Range,
                IsWholePartitionFrame: window.Frame?.Top.WindowDelimiterType == WindowDelimiterType.UnboundedPreceding
                    && window.Frame.Bottom?.WindowDelimiterType == WindowDelimiterType.UnboundedFollowing,
                RowsFrameColumns: IsLagOrLead(winCall.FunctionName.Value)
                    ? LagLeadFrameColumnCount(winCall)
                    : RowsFrameColumnCount(window.Frame));
        }

        var (projectedOp, projScope, projCols) = BindProjection(current, spec.SelectElements, ctx, scope);
        current = projectedOp;

        if (spec.UniqueRowFilter == UniqueRowFilter.Distinct)
        {
            var distinctCols = EquatableList.From(projScope.AllLocalCols());
            current = new RelGroupBy(current, distinctCols, distinctCols, HasAggregateExpressions: false);
        }

        if (spec.OrderByClause is not null)
        {
            current = BindOrderBy(current, spec.OrderByClause, projScope, scope, projCols, ctx);
        }

        if (spec.TopRowFilter is not null || spec.OffsetClause is not null)
        {
            current = BindTop(current, spec.TopRowFilter, spec.OffsetClause);
        }

        outputScope = projScope;
        return current;
    }

    private static bool IsLagOrLead(string function) => AggregateKinds.Of(function) is AggregateKinds.Lag or AggregateKinds.Lead;

    private static int LagLeadFrameColumnCount(FunctionCall call) =>
        call.IgnoreRespectNulls is { Count: > 0 } words && string.Equals(words[0].Value, "IGNORE", StringComparison.OrdinalIgnoreCase)
            ? 2
            : 3;

    private static bool SpoolsUnderTheDefaultFrame(string function) =>
        AggregateKinds.Of(function) is not null && !IsLagOrLead(function)
        || function.Equals("FIRST_VALUE", StringComparison.OrdinalIgnoreCase)
        || function.Equals("LAST_VALUE", StringComparison.OrdinalIgnoreCase);

    private static int RowsFrameColumnCount(WindowFrameClause? frame)
    {
        if (frame is not { WindowFrameType: WindowFrameType.Rows })
        {
            return 0;
        }

        var bounds = 1;
        if (frame.Top.WindowDelimiterType is WindowDelimiterType.ValuePreceding or WindowDelimiterType.ValueFollowing)
        {
            bounds++;
        }

        if (frame.Bottom?.WindowDelimiterType is WindowDelimiterType.ValuePreceding or WindowDelimiterType.ValueFollowing)
        {
            bounds++;
        }

        return bounds;
    }

    private static bool RunsOnlyInRowMode(FunctionCall call, OrderByClause? order, WindowFrameClause? frame)
    {
        var name = call.FunctionName.Value.ToUpperInvariant();
        var isDefaultOrRangeToCurrentRow = frame is null
            || frame.WindowFrameType == WindowFrameType.Range && frame.Bottom?.WindowDelimiterType != WindowDelimiterType.UnboundedFollowing;
        return name switch
        {
            "FIRST_VALUE" or "LAST_VALUE" => order is not null && isDefaultOrRangeToCurrentRow,
            "CHECKSUM_AGG" => frame is null,
            _ => false,
        };
    }

    private static (IList<ScalarExpression>? Partitions, OrderByClause? Order, WindowFrameClause? Frame) ResolveWindow(
        OverClause? over, WindowClause? clause)
    {
        var partitions = over?.Partitions is { Count: > 0 } own ? own : null;
        var order = over?.OrderByClause;
        var frame = over?.WindowFrameClause;
        var name = over?.WindowName?.Value;
        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        while (name is not null && visited.Add(name))
        {
            var definition = clause?.WindowDefinition.FirstOrDefault(
                candidate => string.Equals(candidate.WindowName.Value, name, StringComparison.OrdinalIgnoreCase));
            if (definition is null)
            {
                break;
            }

            partitions ??= definition.Partitions is { Count: > 0 } inherited ? inherited : null;
            order ??= definition.OrderByClause;
            frame ??= definition.WindowFrameClause;
            name = definition.RefWindowName?.Value;
        }

        return (partitions, order, frame);
    }

    private static (RelOp Op, BindScope OutputScope, List<ColRefId> OrderedCols) BindProjection(
        RelOp child,
        IList<SelectElement> selectElements,
        AlgebrizerContext ctx,
        BindScope inputScope)
    {
        var outputScope = new BindScope(inputScope.Parent);
        var outCols = new List<ColRefId>();
        var assignments = new List<ProjectAssignment>();

        foreach (var elem in selectElements)
        {
            switch (elem)
            {
                case SelectStarExpression star:
                    var qualifier = star.Qualifier?.Identifiers.LastOrDefault()?.Value;
                    foreach (var (colName, colRef) in inputScope.AllAliasColumns(qualifier))
                    {
                        outCols.Add(colRef);
                        outputScope.AddColumn(qualifier ?? "proj", colName, colRef);
                    }

                    break;

                case SelectScalarExpression scalarElem:
                    var boundExpr = BindScalar(scalarElem.Expression, ctx, inputScope);
                    var aliasName = scalarElem.ColumnName?.Value;
                    if (boundExpr is ScaColRef existingCol)
                    {
                        outCols.Add(existingCol.ColRef);
                        var resolvedName = aliasName ?? ctx.ColRefs.Get(existingCol.ColRef).BaseColumnName ?? "col";
                        outputScope.AddColumn("proj", resolvedName, existingCol.ColRef);
                    }
                    else
                    {
                        var compName = aliasName ?? $"expr{outCols.Count}";
                        var compType = ScalarTypeBinder.InferType(boundExpr, ctx.ColRefs, ctx.Catalog);
                        var compCol = ctx.ColRefs.AllocateComputed(compName, compType, true, boundExpr);
                        outCols.Add(compCol);
                        assignments.Add(new ProjectAssignment(compCol, boundExpr));
                        outputScope.AddColumn("proj", compName, compCol);
                    }

                    break;
            }
        }

        if (assignments.Count == 0 && outCols.Count == inputScope.AllLocalCols().Count)
        {
            return (child, outputScope, outCols);
        }

        var proj = new RelProject(child, EquatableList.From(outCols), EquatableList.From(assignments));
        return (proj, outputScope, outCols);
    }

    private static RelOp BindSetOperationTail(
        RelOp setOp,
        BinaryQueryExpression bin,
        BindScope outputScope,
        List<ColRefId> columns,
        AlgebrizerContext ctx)
    {
        if (bin.OrderByClause is not null)
        {
            setOp = BindOrderBy(setOp, bin.OrderByClause, outputScope, outputScope, columns, ctx);
        }

        if (bin.OffsetClause is not null)
        {
            setOp = BindTop(setOp, null, bin.OffsetClause);
        }

        return setOp;
    }

    private static RelOp BindBinaryQuery(
        BinaryQueryExpression bin,
        AlgebrizerContext ctx,
        BindScope? parentScope,
        out BindScope outputScope)
    {
        var left = BindQueryExpression(bin.FirstQueryExpression, ctx, parentScope, out var leftScope);
        var right = BindQueryExpression(bin.SecondQueryExpression, ctx, parentScope, out var rightScope);

        var leftCols = leftScope.AllLocalCols();
        var rightCols = rightScope.AllLocalCols();
        var count = Math.Min(leftCols.Count, rightCols.Count);
        if (bin.BinaryQueryExpressionType is BinaryQueryExpressionType.Intersect or BinaryQueryExpressionType.Except)
        {
            var isIntersect = bin.BinaryQueryExpressionType == BinaryQueryExpressionType.Intersect;
            outputScope = new BindScope(parentScope);
            var joinPreds = new List<JoinColPredicate>(count);
            var distinctCols = new List<ColRefId>(count);
            var outColsSetOp = new List<ColRefId>(count);
            var tightened = false;
            for (var i = 0; i < count; i++)
            {
                var lMeta = ctx.ColRefs.Get(leftCols[i]);
                var rMeta = ctx.ColRefs.Get(rightCols[i]);
                joinPreds.Add(new JoinColPredicate(leftCols[i], rightCols[i], ComparisonOperator.Equal, IsNullSafeEqual: lMeta.IsNullable && rMeta.IsNullable));
                distinctCols.Add(leftCols[i]);
                var colName = lMeta.BaseColumnName ?? $"set_col_{i}";
                if (isIntersect && lMeta.IsNullable && !rMeta.IsNullable)
                {
                    var outCol = ctx.ColRefs.AllocateComputed(colName, lMeta.Type, isNullable: false);
                    outColsSetOp.Add(outCol);
                    outputScope.AddColumn("setop", colName, outCol);
                    tightened = true;
                }
                else
                {
                    outColsSetOp.Add(leftCols[i]);
                    outputScope.AddColumn("setop", colName, leftCols[i]);
                }
            }

            var joinKind = isIntersect
                ? JoinKind.LeftSemi
                : JoinKind.LeftAntiSemi;
            RelOp setOp = new RelJoin(left, right, joinKind, EquatableList.From(joinPreds));
            var gbCols = EquatableList.From(distinctCols);
            setOp = new RelGroupBy(setOp, gbCols, gbCols, HasAggregateExpressions: false);
            if (tightened)
            {
                var projections = Enumerable.Range(0, count)
                    .Select(i => new ProjectAssignment(outColsSetOp[i], new ScaColRef(distinctCols[i])))
                    .ToList();
                setOp = new RelProject(setOp, EquatableList.From(outColsSetOp), EquatableList.From(projections));
            }

            return BindSetOperationTail(setOp, bin, outputScope, outColsSetOp, ctx);
        }

        var maps = new List<UnionColumnMap>(count);
        outputScope = new BindScope(parentScope);
        var outCols = new List<ColRefId>(count);

        for (var i = 0; i < count; i++)
        {
            var lMeta = ctx.ColRefs.Get(leftCols[i]);
            var rMeta = ctx.ColRefs.Get(rightCols[i]);
            var dominantType = ExpressionTypeInferencer.MergeBranchTypes([lMeta.Type, rMeta.Type]) ?? lMeta.Type ?? rMeta.Type;
            var colName = lMeta.BaseColumnName ?? $"union_col_{i}";
            var outCol = ctx.ColRefs.AllocateComputed(
                colName,
                dominantType,
                lMeta.IsNullable || rMeta.IsNullable);
            maps.Add(new UnionColumnMap(outCol, leftCols[i], rightCols[i]));
            outCols.Add(outCol);
            outputScope.AddColumn("union", colName, outCol);
        }

        var distinctUnion = bin.BinaryQueryExpressionType == BinaryQueryExpressionType.Union && !bin.All;
        if (distinctUnion)
        {
            left = left is RelGroupBy { IsUnionDistinct: true } leftDistinct ? leftDistinct.Child : left;
            right = right is RelGroupBy { IsUnionDistinct: true } rightDistinct ? rightDistinct.Child : right;
        }

        RelOp unionOp = new RelUnionAll(left, right, EquatableList.From(maps));
        if (distinctUnion)
        {
            var gbCols = EquatableList.From(outCols);
            unionOp = new RelGroupBy(unionOp, gbCols, gbCols, HasAggregateExpressions: false, IsUnionDistinct: true);
        }

        return BindSetOperationTail(unionOp, bin, outputScope, outCols, ctx);
    }

    internal static RelOp BindTableReference(
        TableReference tableRef,
        AlgebrizerContext ctx,
        BindScope outerScope,
        out BindScope localScope)
    {
        switch (tableRef)
        {
            case JoinParenthesisTableReference paren:
                return BindTableReference(paren.Join, ctx, outerScope, out localScope);

            case QualifiedJoin qJoin:
            {
                var left = BindTableReference(qJoin.FirstTableReference, ctx, outerScope, out var leftScope);
                var right = BindTableReference(qJoin.SecondTableReference, ctx, outerScope, out var rightScope);
                localScope = new BindScope(outerScope.Parent);
                localScope.MergeFrom(leftScope);
                localScope.MergeFrom(rightScope);

                var kind = qJoin.QualifiedJoinType switch
                {
                    QualifiedJoinType.Inner => JoinKind.Inner,
                    QualifiedJoinType.LeftOuter => JoinKind.LeftOuter,
                    QualifiedJoinType.RightOuter => JoinKind.RightOuter,
                    QualifiedJoinType.FullOuter => JoinKind.FullOuter,
                    _ => JoinKind.Inner,
                };

                var joinPreds = new List<JoinColPredicate>();
                var residualList = new List<ScalarOp>();
                if (qJoin.SearchCondition is not null)
                {
                    var boundCond = BindScalar(qJoin.SearchCondition, ctx, localScope);
                    SplitJoinCondition(boundCond, leftScope, rightScope, joinPreds, residualList);
                }

                var residual = CombineAnd(residualList);
                return new RelJoin(
                    left,
                    right,
                    kind,
                    EquatableList.From(joinPreds),
                    residual,
                    Hint: qJoin.JoinHint);
            }

            case UnqualifiedJoin uJoin:
            {
                var left = BindTableReference(uJoin.FirstTableReference, ctx, outerScope, out var leftScope);
                var applyScope = new BindScope(leftScope);
                var right = BindTableReference(uJoin.SecondTableReference, ctx, applyScope, out var rightScope);
                localScope = new BindScope(outerScope.Parent);
                localScope.MergeFrom(leftScope);
                localScope.MergeFrom(rightScope);

                var isApply = uJoin.UnqualifiedJoinType is UnqualifiedJoinType.CrossApply or UnqualifiedJoinType.OuterApply;
                var kind = uJoin.UnqualifiedJoinType == UnqualifiedJoinType.OuterApply
                    ? JoinKind.LeftOuter
                    : JoinKind.Inner;
                return new RelJoin(left, right, kind, EquatableList<JoinColPredicate>.Empty, IsApply: isApply);
            }

            case NamedTableReference named:
                return BindNamedTable(named, ctx, outerScope, out localScope);

            case QueryDerivedTable derived:
            {
                var inner = BindQueryExpression(derived.QueryExpression, ctx, outerScope, out var innerScope);
                var alias = derived.Alias?.Value ?? $"derived_{ctx.ColRefs.Count}";
                localScope = new BindScope(outerScope.Parent);
                var cols = innerScope.AllAliasColumns();
                for (var i = 0; i < cols.Count; i++)
                {
                    var name = derived.Columns is { Count: > 0 } && i < derived.Columns.Count
                        ? derived.Columns[i].Value
                        : cols[i].ColName;
                    localScope.AddColumn(alias, name, cols[i].ColRef);
                }

                return inner;
            }

            case PivotedTableReference pivot:
                return PivotUnpivotAlgebrizer.BindPivot(pivot, ctx, outerScope, out localScope);

            case UnpivotedTableReference unpivot:
                return PivotUnpivotAlgebrizer.BindUnpivot(unpivot, ctx, outerScope, out localScope);

            case VariableTableReference varTable:
            {
                var varName = varTable.Variable.Name;
                var varAlias = varTable.Alias?.Value ?? varName;
                if (ctx.Catalog.Find(varName) is not null)
                {
                    return BindCatalogTableByName(varName, varAlias, hints: null, tvfKind: null, ctx, outerScope, out localScope);
                }

                return BindSyntheticTable(varName, varAlias, new SyntheticTableShape(1L, CatalogTableKind.TableVariable, null, null), ctx, outerScope, out localScope);
            }

            case SchemaObjectFunctionTableReference tvf:
            {
                var tvfName = SchemaObjectNameHelper.Qualify(tvf.SchemaObject);
                var tvfBaseName = tvf.SchemaObject.BaseIdentifier.Value;
                var tvfAlias = tvf.Alias?.Value ?? tvfBaseName;
                TableValuedFunctionKind? tvfKind = ctx.Catalog.TryGetTableValuedFunctionKind(tvfName, out var k) ? k : null;
                if (tvfKind != TableValuedFunctionKind.MultiStatement
                    && InlineTvfExpander.TryExpand(tvf, tvfName, tvfAlias, ctx, outerScope, out var expandedOp, out localScope))
                {
                    return expandedOp;
                }

                if (ctx.Catalog.Find(tvfName) is null)
                {
                    if (TryBindBuiltInTvf(tvfBaseName, tvf.Parameters, tvfAlias, ctx, outerScope, out var builtInOp, out localScope))
                    {
                        return builtInOp;
                    }

                    return BindSyntheticTable(
                        tvfName,
                        tvfAlias,
                        new SyntheticTableShape(100L, CatalogTableKind.Table, tvfKind ?? TableValuedFunctionKind.MultiStatement, null),
                        ctx,
                        outerScope,
                        out localScope);
                }

                return BindCatalogTableByName(tvfName, tvfAlias, hints: null, tvfKind, ctx, outerScope, out localScope);
            }

            case GlobalFunctionTableReference gtvf:
            {
                var gName = gtvf.Name.Value;
                var gAlias = gtvf.Alias?.Value ?? gName;
                if (TryBindBuiltInTvf(gName, gtvf.Parameters, gAlias, ctx, outerScope, out var builtInOp, out localScope))
                {
                    return builtInOp;
                }

                localScope = new BindScope(outerScope.Parent);
                return new RelUnmodeled($"Unsupported global TVF '{gName}'.");
            }

            case OpenJsonTableReference openJson:
                return BindOpenJson(openJson, ctx, outerScope, out localScope);

            case InlineDerivedTable inlineTbl:
            {
                var alias = inlineTbl.Alias?.Value ?? $"values_{ctx.ColRefs.Count}";
                localScope = new BindScope(outerScope.Parent);
                var outCols = new List<ColRefId>(inlineTbl.Columns.Count);
                foreach (var columnName in inlineTbl.Columns.Select(col => col.Value))
                {
                    var cid = ctx.ColRefs.AllocateComputed($"{alias}.{columnName}", null, true);
                    outCols.Add(cid);
                    localScope.AddColumn(alias, columnName, cid);
                }

                return new RelConstTableGet(inlineTbl.RowValues.Count, EquatableList.From(outCols));
            }

            default:
                localScope = new BindScope(outerScope.Parent);
                return new RelUnmodeled($"Unsupported TableReference '{tableRef.GetType().Name}'.");
        }
    }

    private static RelOp BindNamedTable(
        NamedTableReference named,
        AlgebrizerContext ctx,
        BindScope outerScope,
        out BindScope localScope)
    {
        var qualifiedName = SchemaObjectNameHelper.Qualify(named.SchemaObject);
        var resolvedQualifiedName = ctx.Catalog.ResolveSynonymName(qualifiedName);
        var baseName = named.SchemaObject.BaseIdentifier.Value;
        var alias = named.Alias?.Value ?? baseName;

        if (named.TemporalClause is not null)
        {
            localScope = new BindScope(outerScope.Parent);
            return new RelUnmodeled("A FOR SYSTEM_TIME clause reads the history table as well.");
        }

        if (named.SchemaObject.SchemaIdentifier is null && ctx.ActiveRecursiveCtes.TryGetValue(baseName, out var recInfo))
        {
            localScope = new BindScope(outerScope.Parent);
            var recCols = new List<ColRefId>(recInfo.SpoolCols.Count);
            for (var i = 0; i < recInfo.SpoolCols.Count; i++)
            {
                var srcMeta = ctx.ColRefs.Get(recInfo.SpoolCols[i]);
                var recCol = ctx.ColRefs.AllocateComputed(recInfo.ColumnNames[i], srcMeta.Type, srcMeta.IsNullable);
                recCols.Add(recCol);
                localScope.AddColumn(alias, recInfo.ColumnNames[i], recCol);
            }

            return new RelRecRef(recInfo.SpoolName, EquatableList.From(recCols));
        }

        if (named.SchemaObject.SchemaIdentifier is null
            && ctx.Ctes.TryGetValue(baseName, out var cte)
            && !ctx.ActiveCtes.Contains(baseName))
        {
            if (RecursiveCteAlgebrizer.IsSelfReferential(cte))
            {
                return RecursiveCteAlgebrizer.BindRecursiveCte(cte, alias, ctx, outerScope, out localScope);
            }

            if (ctx.Depth < MaxExpansionDepth)
            {
                ctx.ActiveCtes.Add(baseName);
                ctx.Depth++;
                try
                {
                    var cteOp = BindQueryExpression(cte.QueryExpression, ctx, outerScope, out var cteScope);
                    localScope = new BindScope(outerScope.Parent);
                    var cteCols = cteScope.AllAliasColumns();
                    for (var i = 0; i < cteCols.Count; i++)
                    {
                        var colName = cte.Columns is { Count: > 0 } && i < cte.Columns.Count
                            ? cte.Columns[i].Value
                            : cteCols[i].ColName;
                        localScope.AddColumn(alias, colName, cteCols[i].ColRef);
                    }

                    return cteOp;
                }
                finally
                {
                    ctx.Depth--;
                    ctx.ActiveCtes.Remove(baseName);
                }
            }
        }

        var hasNoExpand = named.TableHints is { Count: > 0 }
            && named.TableHints.Any(h => h.HintKind == TableHintKind.NoExpand);
        CheckViewHints(named, resolvedQualifiedName, hasNoExpand, ctx);

        if (!hasNoExpand
            && ctx.Catalog.TryGetViewDefinitionText(resolvedQualifiedName, out var viewSql)
            && !ctx.ActiveViews.Contains(resolvedQualifiedName)
            && ctx.Depth < MaxExpansionDepth)
        {
            var parsedView = SqlScriptParser.ParseCatalogText(ctx.Catalog, resolvedQualifiedName, viewSql);
            if (!parsedView.HasErrors
                && parsedView.Fragment is TSqlScript { Batches: [{ Statements: [SelectStatement viewSelect] }] })
            {
                ctx.ActiveViews.Add(resolvedQualifiedName);
                ctx.Depth++;
                try
                {
                    var viewOp = BindWithCtes(viewSelect.WithCtesAndXmlNamespaces, viewSelect.QueryExpression, ctx, outerScope, out var viewScope);
                    localScope = new BindScope(outerScope.Parent);
                    foreach (var (colName, colRef) in viewScope.AllAliasColumns())
                    {
                        localScope.AddColumn(alias, colName, colRef);
                    }

                    return viewOp;
                }
                finally
                {
                    ctx.Depth--;
                    ctx.ActiveViews.Remove(resolvedQualifiedName);
                }
            }
        }

        var table = ctx.Catalog.Find(resolvedQualifiedName) ?? ctx.Catalog.Find(qualifiedName) ?? ctx.Catalog.Find(baseName);
        if (table is null)
        {
            var isTemp = baseName.StartsWith('#');
            var isTriggerPseudo = named.SchemaObject.SchemaIdentifier is null
                && (baseName.Equals("inserted", StringComparison.OrdinalIgnoreCase)
                    || baseName.Equals("deleted", StringComparison.OrdinalIgnoreCase));
            if (isTriggerPseudo)
            {
                CheckTriggerTableHints(named, ctx);
            }

            if (isTemp || isTriggerPseudo)
            {
                return BindSyntheticTable(
                    qualifiedName,
                    alias,
                    new SyntheticTableShape(isTriggerPseudo ? 1L : 100L, isTemp ? CatalogTableKind.TemporaryTable : CatalogTableKind.Table, null, ExtractTableHints(named.TableHints, named.TableSampleClause)),
                    ctx,
                    outerScope,
                    out localScope);
            }

            localScope = new BindScope(outerScope.Parent);
            return new RelUnmodeled($"Unresolved table '{qualifiedName}'.");
        }

        return BindCatalogTable(table, alias, tvfKind: null, ResolveTableHints(named, table, ctx), ctx, outerScope, out localScope);
    }

    private static IEnumerable<string> IndexNames(IndexTableHint hint)
    {
        foreach (var value in hint.IndexValues)
        {
            if (value.Identifier?.Value is { } name)
            {
                yield return name;
            }
            else if (!string.IsNullOrEmpty(value.Value))
            {
                yield return value.Value;
            }
        }
    }

    private static LogGetTableHints? ExtractTableHints(IList<TableHint>? hints, TableSampleClause? sample)
    {
        var tableSample = sample is not null;
        if ((hints is null || hints.Count == 0) && !tableSample)
        {
            return null;
        }

        List<string>? forcedIndexes = null;
        var forceSeek = false;
        var forceScan = false;
        var lockWords = 0UL;
        string? seekIndex = null;
        var seekColumnCount = 0;
        foreach (var hint in hints ?? [])
        {
            if (hint is IndexTableHint idxHint)
            {
                forcedIndexes ??= [];
                forcedIndexes.AddRange(IndexNames(idxHint));
            }
            else if (hint.HintKind == TableHintKind.ForceSeek)
            {
                forceSeek = true;
                if (hint is ForceSeekTableHint { IndexValue: { } index } seek)
                {
                    seekIndex = index.Identifier?.Value ?? index.Value;
                    seekColumnCount = seek.ColumnValues.Count;
                }
            }
            else if (hint.HintKind == TableHintKind.ForceScan)
            {
                forceScan = true;
            }
            else
            {
                lockWords |= ParsedTableHints.LockWordFlag(hint.HintKind);
            }
        }

        return forcedIndexes is not null || forceSeek || forceScan || tableSample || lockWords != 0
            ? new LogGetTableHints(forcedIndexes, forceSeek, forceScan, tableSample, lockWords, seekIndex, seekColumnCount) { FullSample = IsFullSample(sample) }
            : null;
    }

    private static bool IsFullSample(TableSampleClause? sample) =>
        sample is { TableSampleClauseOption: not TableSampleClauseOption.Rows, SampleNumber: Literal literal }
        && double.TryParse(literal.Value, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var percent)
        && percent is 100.0;

    internal static void SplitJoinCondition(
        ScalarOp cond,
        BindScope leftScope,
        BindScope rightScope,
        List<JoinColPredicate> joinPreds,
        List<ScalarOp> residualList)
    {
        if (cond is ScaLogical { Operator: LogicalBoolOp.And } andOp)
        {
            foreach (var child in andOp.Children)
            {
                SplitJoinCondition(child, leftScope, rightScope, joinPreds, residualList);
            }

            return;
        }

        if (cond is ScaComp { Left: ScaColRef lCol, Right: ScaColRef rCol } cmp)
        {
            var leftCols = ColRefSet.From(leftScope.AllLocalCols());
            var rightCols = ColRefSet.From(rightScope.AllLocalCols());

            if (leftCols.Contains(lCol.ColRef) && rightCols.Contains(rCol.ColRef))
            {
                joinPreds.Add(new JoinColPredicate(lCol.ColRef, rCol.ColRef, cmp.Operator, cmp.IsNullSafe));
                return;
            }

            if (leftCols.Contains(rCol.ColRef) && rightCols.Contains(lCol.ColRef))
            {
                joinPreds.Add(new JoinColPredicate(rCol.ColRef, lCol.ColRef, ScalarOp.FlipComparison(cmp.Operator), cmp.IsNullSafe));
                return;
            }
        }

        residualList.Add(cond);
    }

    private static RelOp BindOrderBy(
        RelOp child,
        OrderByClause orderBy,
        BindScope projScope,
        BindScope inputScope,
        List<ColRefId> projCols,
        AlgebrizerContext ctx)
    {
        var keys = new List<ColRefSortKey>(orderBy.OrderByElements.Count);
        var extraAssigns = new List<ProjectAssignment>();
        var current = child;

        foreach (var elem in orderBy.OrderByElements)
        {
            var desc = elem.SortOrder == SortOrder.Descending;
            if (elem.Expression is IntegerLiteral intLit
                && int.TryParse(intLit.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var ordinal)
                && ordinal >= 1
                && ordinal <= projCols.Count)
            {
                keys.Add(new ColRefSortKey(projCols[ordinal - 1], desc));
                continue;
            }

            if (elem.Expression is ColumnReferenceExpression colRefExpr)
            {
                if (projScope.TryResolve(colRefExpr, out var projCol))
                {
                    keys.Add(new ColRefSortKey(projCol, desc));
                    continue;
                }

                if (inputScope.TryResolve(colRefExpr, out var inputCol))
                {
                    keys.Add(new ColRefSortKey(inputCol, desc));
                    continue;
                }
            }

            var boundExpr = BindScalar(elem.Expression, ctx, projScope);
            if (ContainsUnsupported(boundExpr))
            {
                boundExpr = BindScalar(elem.Expression, ctx, inputScope);
            }

            if (boundExpr is ScaColRef resolvedCol)
            {
                keys.Add(new ColRefSortKey(resolvedCol.ColRef, desc));
            }
            else if (boundExpr is not ScaUnsupported)
            {
                var ordType = ScalarTypeBinder.InferType(boundExpr, ctx.ColRefs, ctx.Catalog);
                var ordCol = ctx.ColRefs.AllocateComputed($"ord{keys.Count}", ordType, isNullable: true, boundExpr);
                extraAssigns.Add(new ProjectAssignment(ordCol, boundExpr));
                keys.Add(new ColRefSortKey(ordCol, desc));
            }
        }

        if (extraAssigns.Count > 0)
        {
            var outCols = new List<ColRefId>(projCols);
            foreach (var a in extraAssigns)
            {
                outCols.Add(a.OutputCol);
            }

            current = new RelProject(current, EquatableList.From(outCols), EquatableList.From(extraAssigns));
        }

        return keys.Count > 0 ? new RelSort(current, EquatableList.From(keys)) : current;
    }

    private static RelTop BindTop(RelOp child, TopRowFilter? topFilter, OffsetClause? offsetClause)
    {
        long? constantCount = null;
        double? percent = null;
        long? offset = null;
        var isVariable = false;
        var withTies = topFilter?.WithTies ?? false;

        if (topFilter is not null)
        {
            if (topFilter.Percent)
            {
                if (TryEvalDouble(topFilter.Expression, out var pct))
                {
                    percent = pct;
                }
                else
                {
                    isVariable = true;
                }
            }
            else if (TryEvalLong(topFilter.Expression, out var cnt))
            {
                constantCount = cnt;
            }
            else
            {
                isVariable = true;
            }
        }

        if (offsetClause is not null)
        {
            if (TryEvalLong(offsetClause.OffsetExpression, out var off))
            {
                offset = off;
            }

            if (offsetClause.FetchExpression is not null && TryEvalLong(offsetClause.FetchExpression, out var fetch))
            {
                constantCount = fetch;
            }
        }

        return new RelTop(child, constantCount, percent, offset, isVariable, withTies);
    }

    private static string? ConvertFlavor(bool isTry, ScalarExpression? style)
    {
        var prefix = isTry ? "TRY" : null;
        while (style is ParenthesisExpression parenthesis)
        {
            style = parenthesis.Expression;
        }

        return style switch
        {
            null => prefix,
            IntegerLiteral literal => $"{prefix}/{literal.Value}",
            _ => $"{prefix}/{Guid.NewGuid():N}",
        };
    }

    internal static ScalarOp BindScalar(TSqlFragment? fragment, AlgebrizerContext ctx, BindScope scope)
    {
        ScalarOp result = fragment switch
        {
            null => new ScaUnsupported("Null expression", ColRefSet.Empty),
            BooleanParenthesisExpression bParen => BindScalar(bParen.Expression, ctx, scope),
            ParenthesisExpression paren => BindScalar(paren.Expression, ctx, scope),
            BooleanBinaryExpression bBin => new ScaLogical(
                bBin.BinaryExpressionType == BooleanBinaryExpressionType.And ? LogicalBoolOp.And : LogicalBoolOp.Or,
                EquatableList.Of(BindScalar(bBin.FirstExpression, ctx, scope), BindScalar(bBin.SecondExpression, ctx, scope))),
            BooleanNotExpression bNot => BindNotExpression(bNot, ctx, scope),
            BooleanComparisonExpression cmp when MapComparison(cmp.ComparisonType) is { } op =>
                new ScaComp(op, BindScalar(cmp.FirstExpression, ctx, scope), BindScalar(cmp.SecondExpression, ctx, scope)),
            BooleanComparisonExpression cmp => new ScaUnsupported($"Unsupported comparison {cmp.ComparisonType}", ColRefSet.Empty),
            DistinctPredicate dist => BindDistinctPredicate(dist, ctx, scope),
            BooleanIsNullExpression isNull => new ScaIsNull(BindScalar(isNull.Expression, ctx, scope), isNull.IsNot),
            BooleanTernaryExpression { TernaryExpressionType: BooleanTernaryExpressionType.Between or BooleanTernaryExpressionType.NotBetween } btw =>
                new ScaBetween(
                    BindScalar(btw.FirstExpression, ctx, scope),
                    BindScalar(btw.SecondExpression, ctx, scope),
                    BindScalar(btw.ThirdExpression, ctx, scope),
                    btw.TernaryExpressionType == BooleanTernaryExpressionType.NotBetween),
            InPredicate inPred when inPred.Subquery is not null =>
                new ScaSubquery(
                    BindQueryExpression(inPred.Subquery.QueryExpression, ctx, scope, out _),
                    inPred.NotDefined ? SubqueryKind.NotIn : SubqueryKind.In,
                    BindScalar(inPred.Expression, ctx, scope)),
            InPredicate inPred => new ScaInList(
                BindScalar(inPred.Expression, ctx, scope),
                EquatableList.From(inPred.Values.Select(v => BindScalar(v, ctx, scope))),
                inPred.NotDefined),
            LikePredicate like => new ScaLike(
                BindScalar(like.FirstExpression, ctx, scope),
                BindScalar(like.SecondExpression, ctx, scope),
                like.NotDefined,
                like.EscapeExpression is not null ? BindScalar(like.EscapeExpression, ctx, scope) : null),
            ExistsPredicate exists => new ScaSubquery(
                BindQueryExpression(exists.Subquery.QueryExpression, ctx, scope, out _),
                SubqueryKind.Exists),
            ScalarSubquery subq => new ScaSubquery(
                BindQueryExpression(subq.QueryExpression, ctx, scope, out _),
                SubqueryKind.Scalar),
            ColumnReferenceExpression colRefExpr => scope.TryResolve(colRefExpr, out var colRef)
                ? new ScaColRef(colRef)
                : new ScaUnsupported($"Unresolved column '{FragmentTextRenderer.Render(colRefExpr)}'", ColRefSet.Empty),
            Literal lit => BindLiteral(lit),
            UnaryExpression unary when unary.UnaryExpressionType == UnaryExpressionType.Negative
                && unary.Expression is IntegerLiteral intLit
                && long.TryParse(intLit.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var negVal) =>
                new ScaConst(-negVal, new SqlType(negVal is >= int.MinValue and <= int.MaxValue ? SqlTypeCategory.Int : SqlTypeCategory.BigInt), false),
            UnaryExpression unary when unary.UnaryExpressionType == UnaryExpressionType.Negative =>
                BindNegation(BindScalar(unary.Expression, ctx, scope)),
            UnaryExpression unary when unary.UnaryExpressionType == UnaryExpressionType.BitwiseNot =>
                BindBitwiseNot(BindScalar(unary.Expression, ctx, scope)),
            UnaryExpression unary when unary.UnaryExpressionType == UnaryExpressionType.Positive =>
                BindScalar(unary.Expression, ctx, scope),
            VariableReference varRef => ctx.TryResolveParam(varRef.Name, out var boundParam)
                ? boundParam
                : new ScaParam(varRef.Name, null),
            BinaryExpression signed when UnarySignPrecedence.Apply(signed) is var regrouped && !ReferenceEquals(regrouped, signed) => BindScalar(regrouped, ctx, scope),
            BinaryExpression binExpr => new ScaArithmetic(
                binExpr.BinaryExpressionType.ToString(),
                BindScalar(binExpr.FirstExpression, ctx, scope),
                BindScalar(binExpr.SecondExpression, ctx, scope)),
            CastCall cast => new ScaConvert(
                BindScalar(cast.Parameter, ctx, scope),
                ResolveTargetType(cast.DataType, ctx),
                IsImplicit: false)
            {
                DeclarationError = DeclaredTypeCheck.Check(cast.DataType, ctx.Catalog.TypeAliases),
            },
            ConvertCall convert => new ScaConvert(
                BindScalar(convert.Parameter, ctx, scope),
                ResolveTargetType(convert.DataType, ctx),
                IsImplicit: false,
                ConvertFlavor(isTry: false, convert.Style))
            {
                DeclarationError = DeclaredTypeCheck.Check(convert.DataType, ctx.Catalog.TypeAliases),
            },
            TryCastCall tryCast => new ScaConvert(
                BindScalar(tryCast.Parameter, ctx, scope),
                ResolveTargetType(tryCast.DataType, ctx),
                IsImplicit: false,
                ConvertFlavor(isTry: true, style: null))
            {
                DeclarationError = DeclaredTypeCheck.Check(tryCast.DataType, ctx.Catalog.TypeAliases),
            },
            TryConvertCall tryConvert => new ScaConvert(
                BindScalar(tryConvert.Parameter, ctx, scope),
                ResolveTargetType(tryConvert.DataType, ctx),
                IsImplicit: false,
                ConvertFlavor(isTry: true, tryConvert.Style))
            {
                DeclarationError = DeclaredTypeCheck.Check(tryConvert.DataType, ctx.Catalog.TypeAliases),
            },
            SearchedCaseExpression searchedCase => new ScaCase(
                EquatableList.From(searchedCase.WhenClauses.Select(w => new ScaCaseBranch(BindScalar(w.WhenExpression, ctx, scope), BindScalar(w.ThenExpression, ctx, scope)))),
                searchedCase.ElseExpression is not null ? BindScalar(searchedCase.ElseExpression, ctx, scope) : null),
            SimpleCaseExpression simpleCase => BindSimpleCase(simpleCase, ctx, scope),
            CoalesceExpression coalesce => new ScaIntrinsic(
                "COALESCE",
                EquatableList.From(coalesce.Expressions.Select(e => BindScalar(e, ctx, scope))),
                RejectsNullArguments: false),
            IIfCall iif => new ScaIntrinsic(
                "IIF",
                EquatableList.Of(
                    BindScalar(iif.Predicate, ctx, scope),
                    BindScalar(iif.ThenExpression, ctx, scope),
                    BindScalar(iif.ElseExpression, ctx, scope)),
                RejectsNullArguments: false),
            NullIfExpression nullIf => new ScaIntrinsic(
                "NULLIF",
                EquatableList.Of(
                    BindScalar(nullIf.FirstExpression, ctx, scope),
                    BindScalar(nullIf.SecondExpression, ctx, scope)),
                RejectsNullArguments: false),
            LeftFunctionCall leftFn => new ScaIntrinsic(
                "LEFT",
                EquatableList.From(leftFn.Parameters.Select(p => BindScalar(p, ctx, scope))),
                RejectsNullArguments: true),
            RightFunctionCall rightFn => new ScaIntrinsic(
                "RIGHT",
                EquatableList.From(rightFn.Parameters.Select(p => BindScalar(p, ctx, scope))),
                RejectsNullArguments: true),
            ParameterlessCall paramless => new ScaIntrinsic(
                BuiltinNameOf(paramless.ParameterlessCallType),
                EquatableList<ScalarOp>.Empty,
                RejectsNullArguments: false),
            AtTimeZoneCall atTz => new ScaIntrinsic(
                "AT TIME ZONE",
                EquatableList.Of(BindScalar(atTz.DateValue, ctx, scope), BindScalar(atTz.TimeZone, ctx, scope)),
                RejectsNullArguments: true),
            FunctionCall func when func.OverClause is not null && ctx.WindowOutputs.TryGetValue(func, out var winOutCol) =>
                new ScaColRef(winOutCol),
            FunctionCall func when func.OverClause is null && AggregateFunctions.Names.Contains(func.FunctionName.Value) =>
                BindAggregateCall(func, ctx, scope, null),
            FunctionCall func => new ScaIntrinsic(
                func.CallTarget is MultiPartIdentifierCallTarget { MultiPartIdentifier.Identifiers: [var schema] }
                    ? $"{schema.Value}.{func.FunctionName.Value}"
                    : func.FunctionName.Value,
                EquatableList.From(func.Parameters.Select((p, index) => index == 0 && DatePartKeyword(func, p) is { } keyword ? keyword : BindScalar(p, ctx, scope))),
                RejectsNullArguments: false),
            NextValueForExpression nv => new ScaIntrinsic(
                "NEXT VALUE FOR",
                EquatableList<ScalarOp>.Empty,
                RejectsNullArguments: false,
                ExplicitReturnType: ctx.Catalog.TryGetSequenceType(SchemaObjectNameHelper.Qualify(nv.SequenceName), out var seqType) ? seqType : null),
            FullTextPredicate ft => new ScaIntrinsic(
                ft.FullTextFunctionType.ToString().ToUpperInvariant(),
                EquatableList<ScalarOp>.Empty,
                RejectsNullArguments: false),
            RegexpLikePredicate rx => new ScaIntrinsic(
                "REGEXP_LIKE",
                rx.Flags is not null
                    ? EquatableList.Of(BindScalar(rx.Text, ctx, scope), BindScalar(rx.Pattern, ctx, scope), BindScalar(rx.Flags, ctx, scope))
                    : EquatableList.Of(BindScalar(rx.Text, ctx, scope), BindScalar(rx.Pattern, ctx, scope)),
                RejectsNullArguments: true),
            _ => new ScaUnsupported(fragment.GetType().Name, ColRefSet.Empty),
        };

        if (fragment is PrimaryExpression { Collation.Value: { } collationName })
        {
            result = new ScaCollate(result, collationName);
        }

        return result;
    }

    private static ScaConst? DatePartKeyword(FunctionCall function, ScalarExpression argument) =>
        function.CallTarget is null
        && argument.FirstTokenIndex == argument.LastTokenIndex
        && argument.ScriptTokenStream[argument.FirstTokenIndex].Text is { } text
        && DatePartKeywords.ValueOf(text) is not null
        && BuiltinRuleTable.Find(function.FunctionName.Value, function.Parameters.Count) is { } entry
        && DatePartKeywords.TakesKeyword(entry.Id)
            ? new ScaConst(text, null, false)
            : null;

    private static ScaUnsupported BindBitwiseNot(ScalarOp operand) =>
        new(nameof(UnaryExpression), ColRefSet.Empty) { ComplementOperand = operand };

    private static ScaCase BindSimpleCase(SimpleCaseExpression simple, AlgebrizerContext ctx, BindScope scope)
    {
        var input = BindScalar(simple.InputExpression, ctx, scope);
        var branches = simple.WhenClauses
            .Select(w => new ScaCaseBranch(
                new ScaComp(ComparisonOperator.Equal, input, BindScalar(w.WhenExpression, ctx, scope)),
                BindScalar(w.ThenExpression, ctx, scope)))
            .ToList();
        var elseExpr = simple.ElseExpression is not null ? BindScalar(simple.ElseExpression, ctx, scope) : null;
        return new ScaCase(EquatableList.From(branches), elseExpr);
    }

    private static ScalarOp BindNotExpression(BooleanNotExpression bNot, AlgebrizerContext ctx, BindScope scope)
    {
        var inner = bNot.Expression;
        while (inner is BooleanParenthesisExpression p)
        {
            inner = p.Expression;
        }

        if (inner is ExistsPredicate exists)
        {
            return new ScaSubquery(
                BindQueryExpression(exists.Subquery.QueryExpression, ctx, scope, out _),
                SubqueryKind.NotExists);
        }

        if (inner is InPredicate inPred)
        {
            if (inPred.Subquery is not null)
            {
                var subOp = BindQueryExpression(inPred.Subquery.QueryExpression, ctx, scope, out _);
                return new ScaSubquery(
                    subOp,
                    inPred.NotDefined ? SubqueryKind.In : SubqueryKind.NotIn,
                    BindScalar(inPred.Expression, ctx, scope));
            }

            return new ScaInList(
                BindScalar(inPred.Expression, ctx, scope),
                EquatableList.From(inPred.Values.Select(v => BindScalar(v, ctx, scope))),
                !inPred.NotDefined);
        }

        return new ScaLogical(LogicalBoolOp.Not, EquatableList.Of(BindScalar(bNot.Expression, ctx, scope)));
    }

    private static string BuiltinNameOf(ParameterlessCallType call) => call switch
    {
        ParameterlessCallType.CurrentUser or ParameterlessCallType.SessionUser or ParameterlessCallType.User => "user_name",
        ParameterlessCallType.SystemUser => "suser_sname",
        _ => call.ToString(),
    };

    private static SqlType ResolveTargetType(DataTypeReference dataType, AlgebrizerContext ctx) =>
        SqlTypeReferenceResolver.Resolve(dataType, columnCollation: null, ctx.Catalog.TypeAliases, unsizedStringOrBinaryDefaultLength: 30)
        ?? new SqlType(SqlTypeCategory.VarChar, Length: 30);

    private static ScalarOp BindNegation(ScalarOp operand) => operand switch
    {
        ScaConst { IsNull: false, Value: decimal number } constant when -number != int.MinValue => constant with { Value = -number },
        ScaConst { IsNull: false, Value: long number } when -number is >= int.MinValue and <= int.MaxValue =>
            new ScaConst(-number, new SqlType(SqlTypeCategory.Int), false),
        ScaConst { IsNull: false, Value: long number } constant when number != long.MinValue => constant with { Value = -number },
        _ => new ScaArithmetic("Subtract", new ScaConst(0, new SqlType(SqlTypeCategory.Int), false), operand) { IsUnary = true },
    };

    private static ScaConst BindLiteral(Literal lit)
    {
        if (lit is NullLiteral)
        {
            return new ScaConst(null, null, true);
        }

        var resolvedType = LiteralTypeResolver.Resolve(lit);
        object? value = lit switch
        {
            IntegerLiteral i when long.TryParse(i.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var v) => v,
            NumericLiteral n when decimal.TryParse(n.Value, NumberStyles.Number, CultureInfo.InvariantCulture, out var d) => d,
            StringLiteral s => s.Value,
            _ => lit.Value,
        };

        return new ScaConst(value, resolvedType, false);
    }

    private static ComparisonOperator? MapComparison(BooleanComparisonType type) => type switch
    {
        BooleanComparisonType.Equals => ComparisonOperator.Equal,
        BooleanComparisonType.NotEqualToBrackets or BooleanComparisonType.NotEqualToExclamation => ComparisonOperator.NotEqual,
        BooleanComparisonType.LessThan => ComparisonOperator.LessThan,
        BooleanComparisonType.LessThanOrEqualTo => ComparisonOperator.LessThanOrEqual,
        BooleanComparisonType.GreaterThan => ComparisonOperator.GreaterThan,
        BooleanComparisonType.GreaterThanOrEqualTo => ComparisonOperator.GreaterThanOrEqual,
        _ => null,
    };

    private static bool TryEvalDouble(ScalarExpression? expr, out double value)
    {
        switch (expr)
        {
            case ParenthesisExpression paren:
                return TryEvalDouble(paren.Expression, out value);
            case IntegerLiteral intLit when double.TryParse(intLit.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed):
                value = parsed;
                return true;
            case NumericLiteral numLit when double.TryParse(numLit.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed):
                value = parsed;
                return true;
            default:
                value = 0.0;
                return false;
        }
    }

    private static bool TryEvalLong(ScalarExpression? expr, out long value)
    {
        while (expr is ParenthesisExpression p)
        {
            expr = p.Expression;
        }

        if (expr is IntegerLiteral intLit && long.TryParse(intLit.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out value))
        {
            return true;
        }

        value = 0;
        return false;
    }

    internal static ScalarOp? CombineAnd(List<ScalarOp> conjuncts) => conjuncts.Count switch
    {
        0 => null,
        1 => conjuncts[0],
        _ => new ScaLogical(LogicalBoolOp.And, EquatableList.From(conjuncts)),
    };

    private static List<ColRefId> CollectDistinctAggregateCols(
        IList<SelectElement> elements,
        AlgebrizerContext ctx,
        BindScope scope)
    {
        var collector = new AggregateCollector(distinctOnly: true);
        foreach (var elem in elements)
        {
            elem.Accept(collector);
        }

        var result = new List<ColRefId>(collector.Functions.Count);
        foreach (var argument in collector.Functions.Where(fn => fn.Parameters.Count > 0).Select(fn => fn.Parameters[0]))
        {
            if (BindScalar(argument, ctx, scope) is ScaColRef colRef && !result.Contains(colRef.ColRef))
            {
                result.Add(colRef.ColRef);
            }
        }

        return result;
    }

    private static bool HasMinMaxOrDistinctAggregate(IList<SelectElement> elements, BooleanExpression? havingExpr)
    {
        var collector = new AggregateCollector(distinctOnly: false);
        foreach (var elem in elements)
        {
            elem.Accept(collector);
        }

        havingExpr?.Accept(collector);
        return collector.Functions.Any(fn =>
            fn.UniqueRowFilter == UniqueRowFilter.Distinct
            || fn.FunctionName.Value.Equals("MIN", StringComparison.OrdinalIgnoreCase)
            || fn.FunctionName.Value.Equals("MAX", StringComparison.OrdinalIgnoreCase));
    }

    private static bool AllAggregatesInvariantToDuplicates(IList<SelectElement> elements, BooleanExpression? havingExpr)
    {
        var collector = new AggregateCollector(distinctOnly: false);
        foreach (var elem in elements)
        {
            elem.Accept(collector);
        }

        havingExpr?.Accept(collector);
        return collector.Functions.All(fn =>
            fn.FunctionName.Value.Equals("MIN", StringComparison.OrdinalIgnoreCase)
            || fn.FunctionName.Value.Equals("MAX", StringComparison.OrdinalIgnoreCase));
    }

    private static bool HasMinMaxOverStringOrBinary(
        IList<SelectElement> elements,
        BooleanExpression? havingExpr,
        AlgebrizerContext ctx,
        BindScope scope)
    {
        var collector = new AggregateCollector(distinctOnly: false);
        foreach (var elem in elements)
        {
            elem.Accept(collector);
        }

        havingExpr?.Accept(collector);
        return collector.Functions.Any(fn => IsMinMaxOverStringOrBinary(fn, ctx, scope));
    }

    private static bool IsMinMaxOverStringOrBinary(FunctionCall fn, AlgebrizerContext ctx, BindScope scope) =>
        (fn.FunctionName.Value.Equals("MIN", StringComparison.OrdinalIgnoreCase)
            || fn.FunctionName.Value.Equals("MAX", StringComparison.OrdinalIgnoreCase))
        && fn.Parameters is [var argument]
        && ScalarTypeBinder.InferType(BindScalar(argument, ctx, scope), ctx.ColRefs, ctx.Catalog) is { } type
        && (type.IsStringFamily || type.IsBinaryFamily);

    private static List<ColRefId> CollectAggregateInputCols(
        IList<SelectElement> elements,
        BooleanExpression? havingExpr,
        AlgebrizerContext ctx,
        BindScope scope)
    {
        var collector = new AggregateCollector(distinctOnly: false);
        foreach (var elem in elements)
        {
            elem.Accept(collector);
        }

        havingExpr?.Accept(collector);

        var result = new List<ColRefId>();
        var seen = ColRefSet.Empty;
        foreach (var fn in collector.Functions)
        {
            foreach (var param in fn.Parameters)
            {
                var bound = BindScalar(param, ctx, scope);
                foreach (var colRef in bound.UsedColRefs().ToList().Where(colRef => !seen.Contains(colRef)))
                {
                    seen = seen.Add(colRef);
                    result.Add(colRef);
                }
            }
        }

        return result;
    }

    private static EquatableList<GroupByAggregate>? CollectAggregates(QuerySpecification spec, AlgebrizerContext ctx, BindScope scope)
    {
        var collector = new AggregateCollector(distinctOnly: false);
        foreach (var elem in spec.SelectElements)
        {
            elem.Accept(collector);
        }

        spec.HavingClause?.SearchCondition.Accept(collector);
        spec.OrderByClause?.Accept(collector);

        var result = new List<GroupByAggregate>();
        foreach (var fn in collector.Functions)
        {
            if (BindScalar(fn, ctx, scope) is not ScaAggFunc bound)
            {
                return null;
            }

            var aggregate = new GroupByAggregate(
                bound.AggregateName.ToUpperInvariant(),
                bound.Argument,
                bound.IsDistinct,
                ScalarTypeBinder.InferType(bound, ctx.ColRefs, ctx.Catalog));
            if (!result.Contains(aggregate))
            {
                result.Add(aggregate);
            }
        }

        return EquatableList.From(result);
    }

    private static bool ContainsAggregates(IList<SelectElement> elements)
    {
        var collector = new AggregateCollector(distinctOnly: false);
        foreach (var elem in elements)
        {
            elem.Accept(collector);
            if (collector.Functions.Count > 0)
            {
                return true;
            }
        }

        return false;
    }

    private static List<FunctionCall> CollectWindowFunctions(IList<SelectElement> elements)
    {
        var collector = new WindowFunctionCollector();
        foreach (var elem in elements)
        {
            elem.Accept(collector);
        }

        return collector.Functions;
    }

    private readonly record struct DmlClauses(FromClause? FromClause, TableReference? Target, WhereClause? WhereClause, TopRowFilter? TopRowFilter, IList<SetClause>? SetClauses);

    private static RelOp BindUpdateOrDelete(
        WithCtesAndXmlNamespaces? withClause,
        DmlClauses clauses,
        IList<OptimizerHint>? stmtHints,
        AlgebrizerContext ctx,
        List<OptimizerHint> hints)
    {
        var (fromClause, target, whereClause, topRowFilter, setClauses) = clauses;

        if (stmtHints is { Count: > 0 })
        {
            hints.AddRange(stmtHints);
        }

        var savedCtes = new Dictionary<string, CommonTableExpression>(ctx.Ctes, StringComparer.OrdinalIgnoreCase);
        if (withClause?.CommonTableExpressions is { Count: > 0 } ctes)
        {
            foreach (var cte in ctes)
            {
                ctx.Ctes[cte.ExpressionName.Value] = cte;
            }
        }

        try
        {
            var scope = new BindScope();
            RelOp current;
            if (fromClause is { TableReferences.Count: > 0 })
            {
                current = BindTableReference(fromClause.TableReferences[0], ctx, scope, out var firstScope);
                scope.MergeFrom(firstScope);
                for (var i = 1; i < fromClause.TableReferences.Count; i++)
                {
                    var right = BindTableReference(fromClause.TableReferences[i], ctx, scope, out var rightScope);
                    scope.MergeFrom(rightScope);
                    current = new RelJoin(current, right, JoinKind.Inner, EquatableList<JoinColPredicate>.Empty);
                }

                if (target is not null && !FromClauseContainsTarget(fromClause, target))
                {
                    var targetOp = BindTableReference(target, ctx, scope, out var targetScope);
                    scope.MergeFrom(targetScope);
                    current = new RelJoin(current, targetOp, JoinKind.Inner, EquatableList<JoinColPredicate>.Empty);
                }
            }
            else if (target is not null)
            {
                current = BindTableReference(target, ctx, scope, out var targetScope);
                scope.MergeFrom(targetScope);
            }
            else
            {
                return new RelUnmodeled("DML statement has no target or FROM clause.");
            }

            if (whereClause?.SearchCondition is { } whereExpr)
            {
                current = new RelSelect(current, BindScalar(whereExpr, ctx, scope));
            }

            if (setClauses is { Count: > 0 })
            {
                var assigns = new List<ProjectAssignment>(setClauses.Count);
                var outCols = new List<ColRefId>(scope.AllLocalCols());
                foreach (var sc in setClauses)
                {
                    if (sc is AssignmentSetClause asc && asc.NewValue is not null)
                    {
                        var val = BindScalar(asc.NewValue, ctx, scope);
                        var valType = ScalarTypeBinder.InferType(val, ctx.ColRefs, ctx.Catalog);
                        var targetCol = asc.Column is not null && scope.TryResolve(asc.Column, out var resolvedTarget)
                            ? resolvedTarget
                            : ctx.ColRefs.AllocateComputed($"set_{assigns.Count}", valType, isNullable: true, val);
                        assigns.Add(new ProjectAssignment(targetCol, val));
                        if (!outCols.Contains(targetCol))
                        {
                            outCols.Add(targetCol);
                        }
                    }
                }

                if (assigns.Count > 0)
                {
                    current = new RelProject(current, EquatableList.From(outCols), EquatableList.From(assigns));
                }
            }

            if (topRowFilter is not null)
            {
                current = BindTop(current, topRowFilter, null);
            }

            return current;
        }
        finally
        {
            ctx.Ctes.Clear();
            foreach (var kv in savedCtes)
            {
                ctx.Ctes[kv.Key] = kv.Value;
            }
        }
    }

    private static RelOp BindCatalogTableByName(
        string name,
        string alias,
        LogGetTableHints? hints,
        TableValuedFunctionKind? tvfKind,
        AlgebrizerContext ctx,
        BindScope outerScope,
        out BindScope localScope)
    {
        var table = ctx.Catalog.Find(name);
        if (table is null)
        {
            localScope = new BindScope(outerScope.Parent);
            return new RelUnmodeled($"Unresolved table '{name}'.");
        }

        return BindCatalogTable(table, alias, tvfKind, hints, ctx, outerScope, out localScope);
    }

    private readonly record struct SyntheticTableShape(long RowCount, CatalogTableKind Kind, TableValuedFunctionKind? TvfKind, LogGetTableHints? Hints);

    private static RelGet BindSyntheticTable(
        string name,
        string alias,
        SyntheticTableShape shape,
        AlgebrizerContext ctx,
        BindScope outerScope,
        out BindScope localScope)
    {
        var (rowCount, kind, tvfKind, hints) = shape;

        var colNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (ctx.ReferencedColsByQualifier.TryGetValue(alias, out var qualifiedCols))
        {
            colNames.UnionWith(qualifiedCols);
        }

        if (ctx.ReferencedColsByQualifier.TryGetValue(name, out var namedCols))
        {
            colNames.UnionWith(namedCols);
        }

        foreach (var colName in ctx.UnqualifiedReferencedCols.Where(colName => !ctx.CatalogColumnNames.Contains(colName)))
        {
            colNames.Add(colName);
        }
        var defaultType = new SqlType(SqlTypeCategory.Int);
        var cols = colNames
            .Select(c => new CatalogColumn(c, defaultType, IsNullable: true, IsIdentity: false, IsComputed: false, IsPersisted: false))
            .ToList();

        var schemaName = string.Empty;
        var tableName = name;
        var dot = name.LastIndexOf('.');
        if (dot > 0)
        {
            schemaName = name[..dot];
            tableName = name[(dot + 1)..];
        }

        var synthTable = new CatalogTable(
            schemaName,
            tableName,
            kind,
            cols,
            [],
            name,
            0,
            RowCount: rowCount,
            DataPageCount: 1);

        localScope = new BindScope(outerScope.Parent);
        var outputCols = new List<ColRefId>(cols.Count);
        var bindings = new List<ColumnBinding>(cols.Count);
        foreach (var col in cols)
        {
            var colRef = ctx.ColRefs.AllocateBaseColumn(synthTable, col, alias);
            outputCols.Add(colRef);
            bindings.Add(new ColumnBinding(col.Name, colRef));
            localScope.AddColumn(alias, col.Name, colRef);
        }

        return new RelGet(
            synthTable,
            alias,
            EquatableList.From(outputCols),
            EquatableList.From(bindings),
            tvfKind,
            hints);
    }

    private static RelGet BindSyntheticTable(
        CatalogTable table,
        string alias,
        AlgebrizerContext ctx,
        BindScope outerScope,
        out BindScope localScope) =>
        BindCatalogTable(table, alias, TableValuedFunctionKind.Inline, hints: null, ctx, outerScope, out localScope);

    private static ScalarOp BindDistinctPredicate(DistinctPredicate dist, AlgebrizerContext ctx, BindScope scope)
    {
        var eq = new ScaComp(
            ComparisonOperator.Equal,
            BindScalar(dist.FirstExpression, ctx, scope),
            BindScalar(dist.SecondExpression, ctx, scope),
            IsNullSafe: true);
        return dist.IsNot
            ? eq
            : new ScaLogical(LogicalBoolOp.Not, EquatableList.Of<ScalarOp>(eq));
    }

    private static bool TryBindBuiltInTvf(
        string name,
        IList<ScalarExpression> parameters,
        string alias,
        AlgebrizerContext ctx,
        BindScope outerScope,
        out RelOp op,
        out BindScope localScope)
    {
        List<CatalogColumn> cols;
        long rowCount = 50;

        if (name.Equals("GENERATE_SERIES", StringComparison.OrdinalIgnoreCase))
        {
            cols = [new CatalogColumn(ValueColumn, new SqlType(SqlTypeCategory.Int), false, false, false, false)];
            if (parameters.Count >= 2
                && TryEvalLong(parameters[0], out var start)
                && TryEvalLong(parameters[1], out var stop))
            {
                var step = parameters.Count >= 3 && TryEvalLong(parameters[2], out var s) && s != 0 ? s : 1;
                if ((step > 0 && stop >= start) || (step < 0 && stop <= start))
                {
                    rowCount = Math.Max(1, Math.Abs(stop - start) / Math.Abs(step) + 1);
                }
                else
                {
                    rowCount = 0;
                }
            }
        }
        else if (name.Equals("STRING_SPLIT", StringComparison.OrdinalIgnoreCase))
        {
            cols =
            [
                new CatalogColumn(ValueColumn, new SqlType(SqlTypeCategory.NVarChar, Length: 4000), false, false, false, false),
                new CatalogColumn("ordinal", new SqlType(SqlTypeCategory.BigInt), false, false, false, false),
            ];
        }
        else if (name.Equals("REGEXP_MATCHES", StringComparison.OrdinalIgnoreCase))
        {
            cols =
            [
                new CatalogColumn("match_id", new SqlType(SqlTypeCategory.BigInt), false, false, false, false),
                new CatalogColumn("start_position", new SqlType(SqlTypeCategory.Int), false, false, false, false),
                new CatalogColumn("end_position", new SqlType(SqlTypeCategory.Int), false, false, false, false),
                new CatalogColumn("match_value", new SqlType(SqlTypeCategory.NVarChar, Length: 4000), true, false, false, false),
                new CatalogColumn("substring_matches", new SqlType(SqlTypeCategory.Json), true, false, false, false),
            ];
        }
        else if (name.Equals("REGEXP_SPLIT_TO_TABLE", StringComparison.OrdinalIgnoreCase))
        {
            cols =
            [
                new CatalogColumn(ValueColumn, new SqlType(SqlTypeCategory.NVarChar, Length: 4000), true, false, false, false),
                new CatalogColumn("ordinal", new SqlType(SqlTypeCategory.BigInt), false, false, false, false),
            ];
        }
        else if (name.Equals("UNPACK_INT", StringComparison.OrdinalIgnoreCase))
        {
            cols =
            [
                new CatalogColumn(ValueColumn, new SqlType(SqlTypeCategory.Int), false, false, false, false),
            ];
        }
        else
        {
            op = null!;
            localScope = null!;
            return false;
        }

        var table = new CatalogTable(
            SchemaName: "sys",
            Name: name.ToUpperInvariant(),
            Kind: CatalogTableKind.Table,
            Columns: cols,
            Indexes: [],
            SourcePath: name,
            SourceLine: 0,
            RowCount: rowCount);

        op = BindSyntheticTable(table, alias, ctx, outerScope, out localScope);
        return true;
    }

    private static RelGet BindOpenJson(
        OpenJsonTableReference openJson,
        AlgebrizerContext ctx,
        BindScope outerScope,
        out BindScope localScope)
    {
        var alias = openJson.Alias?.Value ?? "openjson";
        var cols = new List<CatalogColumn>();
        if (openJson.SchemaDeclarationItems is { Count: > 0 } schemaItems)
        {
            foreach (var definition in schemaItems.Select(item => item.ColumnDefinition))
            {
                if (definition is ColumnDefinition colDef)
                {
                    var colType = colDef.DataType is not null
                        ? SqlTypeReferenceResolver.Resolve(colDef.DataType, null, ctx.Catalog.TypeAliases, 4000)
                        : new SqlType(SqlTypeCategory.NVarChar, Length: 4000);
                    cols.Add(new CatalogColumn(colDef.ColumnIdentifier.Value, colType, true, false, false, false));
                }
                else if (definition?.ColumnIdentifier is { } colId)
                {
                    cols.Add(new CatalogColumn(colId.Value, new SqlType(SqlTypeCategory.NVarChar, Length: 4000), true, false, false, false));
                }
            }
        }
        else
        {
            cols.Add(new CatalogColumn("key", new SqlType(SqlTypeCategory.NVarChar, Length: 4000), false, false, false, false));
            cols.Add(new CatalogColumn(ValueColumn, new SqlType(SqlTypeCategory.NVarChar, IsMax: true), true, false, false, false));
            cols.Add(new CatalogColumn("type", new SqlType(SqlTypeCategory.TinyInt), false, false, false, false));
        }

        var table = new CatalogTable(
            SchemaName: "sys",
            Name: "OPENJSON",
            Kind: CatalogTableKind.Table,
            Columns: cols,
            Indexes: [],
            SourcePath: "OPENJSON",
            SourceLine: 0,
            RowCount: 50);

        return BindSyntheticTable(table, alias, ctx, outerScope, out localScope);
    }

    private static RelGet BindCatalogTable(
        CatalogTable table,
        string alias,
        TableValuedFunctionKind? tvfKind,
        LogGetTableHints? hints,
        AlgebrizerContext ctx,
        BindScope outerScope,
        out BindScope localScope)
    {
        localScope = new BindScope(outerScope.Parent);
        var outputCols = new List<ColRefId>(table.Columns.Count);
        var bindings = new List<ColumnBinding>(table.Columns.Count);
        foreach (var col in table.Columns)
        {
            var colRef = ctx.ColRefs.AllocateBaseColumn(table, col, alias);
            outputCols.Add(colRef);
            bindings.Add(new ColumnBinding(col.Name, colRef));
            localScope.AddColumn(alias, col.Name, colRef);
            ctx.CatalogColumnNames.Add(col.Name);
        }

        return new RelGet(
            table,
            alias,
            EquatableList.From(outputCols),
            EquatableList.From(bindings),
            tvfKind,
            hints);
    }

    private static ScalarOp BindScalarWithColTable(
        TSqlFragment fragment,
        AlgebrizerContext ctx,
        BindScope scope,
        ColRefTable colRefs)
    {
        if (fragment is ColumnReferenceExpression colRefExpr && scope.TryResolve(colRefExpr, out var resolved))
        {
            return new ScaColRef(resolved);
        }

        return fragment switch
        {
            BooleanParenthesisExpression bp => BindScalarWithColTable(bp.Expression, ctx, scope, colRefs),
            BooleanBinaryExpression bb => new ScaLogical(
                bb.BinaryExpressionType == BooleanBinaryExpressionType.And ? LogicalBoolOp.And : LogicalBoolOp.Or,
                EquatableList.Of(
                    BindScalarWithColTable(bb.FirstExpression, ctx, scope, colRefs),
                    BindScalarWithColTable(bb.SecondExpression, ctx, scope, colRefs))),
            BooleanIsNullExpression isNull => new ScaIsNull(BindScalarWithColTable(isNull.Expression, ctx, scope, colRefs), isNull.IsNot),
            BooleanComparisonExpression cmp when MapComparison(cmp.ComparisonType) is { } op =>
                new ScaComp(op, BindScalarWithColTable(cmp.FirstExpression, ctx, scope, colRefs), BindScalarWithColTable(cmp.SecondExpression, ctx, scope, colRefs)),
            BooleanTernaryExpression { TernaryExpressionType: BooleanTernaryExpressionType.Between or BooleanTernaryExpressionType.NotBetween } btw =>
                new ScaBetween(
                    BindScalarWithColTable(btw.FirstExpression, ctx, scope, colRefs),
                    BindScalarWithColTable(btw.SecondExpression, ctx, scope, colRefs),
                    BindScalarWithColTable(btw.ThirdExpression, ctx, scope, colRefs),
                    btw.TernaryExpressionType == BooleanTernaryExpressionType.NotBetween),
            InPredicate inPred when inPred.Subquery is null =>
                new ScaInList(
                    BindScalarWithColTable(inPred.Expression, ctx, scope, colRefs),
                    EquatableList.From(inPred.Values.Select(v => BindScalarWithColTable(v, ctx, scope, colRefs))),
                    inPred.NotDefined),
            _ => BindScalar(fragment, ctx, scope),
        };
    }

    private static bool IsRankingWindowFunction(string name) =>
        name.Equals("ROW_NUMBER", StringComparison.OrdinalIgnoreCase)
        || name.Equals("RANK", StringComparison.OrdinalIgnoreCase)
        || name.Equals("DENSE_RANK", StringComparison.OrdinalIgnoreCase)
        || name.Equals("NTILE", StringComparison.OrdinalIgnoreCase);

    private sealed class AggregateCollector(bool distinctOnly) : TSqlFragmentVisitor
    {
        private readonly Stack<HashSet<string>> _subqueryTables = new();

        public List<FunctionCall> Functions { get; } = [];

        public override void ExplicitVisit(QuerySpecification node)
        {
            var tables = new TableNameCollector();
            node.FromClause?.Accept(tables);
            _subqueryTables.Push(tables.Names);
            base.ExplicitVisit(node);
            _subqueryTables.Pop();
        }

        public override void Visit(FunctionCall node)
        {
            if (node.OverClause is null
                && (!distinctOnly || node.UniqueRowFilter == UniqueRowFilter.Distinct)
                && AggregateFunctions.Names.Contains(node.FunctionName.Value)
                && BelongsToTheOuterQuery(node))
            {
                Functions.Add(node);
            }

            base.Visit(node);
        }

        private bool BelongsToTheOuterQuery(FunctionCall aggregate)
        {
            if (_subqueryTables.Count == 0)
            {
                return true;
            }

            var columns = new ColumnReferenceCollector();
            foreach (var parameter in aggregate.Parameters)
            {
                parameter.Accept(columns);
            }

            return columns.References.Count > 0 && columns.References.TrueForAll(IsOuterColumn);
        }

        private bool IsOuterColumn(ColumnReferenceExpression column) =>
            column.MultiPartIdentifier?.Identifiers is { Count: > 0 } parts
            && (parts.Count == 1
                ? _subqueryTables.All(tables => tables.Count == 0)
                : _subqueryTables.All(tables => !tables.Contains(parts[^2].Value)));
    }

    private sealed class TableNameCollector : TSqlFragmentVisitor
    {
        public HashSet<string> Names { get; } = new(StringComparer.OrdinalIgnoreCase);

        public override void Visit(TableReferenceWithAlias node)
        {
            var name = node.Alias?.Value ?? (node as NamedTableReference)?.SchemaObject.BaseIdentifier.Value;
            if (name is not null)
            {
                Names.Add(name);
            }
        }

        public override void ExplicitVisit(QuerySpecification node)
        {
        }
    }

    private sealed class ColumnReferenceCollector : TSqlFragmentVisitor
    {
        public List<ColumnReferenceExpression> References { get; } = [];

        public override void Visit(ColumnReferenceExpression node) => References.Add(node);
    }
    private sealed class WindowFunctionCollector : TSqlFragmentVisitor
    {
        public List<FunctionCall> Functions { get; } = [];

        public override void Visit(FunctionCall node)
        {
            if (node.OverClause is not null)
            {
                Functions.Add(node);
            }

            base.Visit(node);
        }
    }

    private static EquatableList<EquatableList<ColRefId>>? TryResolveGroupingSets(GroupByClause clause, AlgebrizerContext ctx, BindScope scope)
    {
        if (clause.GroupingSpecifications.Count != 1)
        {
            return null;
        }

        List<List<ColRefId>>? sets;
        switch (clause.GroupingSpecifications[0])
        {
            case RollupGroupingSpecification rollup:
            {
                var units = ResolveColumnUnits(rollup.Arguments, ctx, scope);
                sets = units is null ? null : [.. Enumerable.Range(0, units.Count + 1).Select(n => units.Take(n).ToList())];
                break;
            }
            case CubeGroupingSpecification cube:
            {
                var units = ResolveColumnUnits(cube.Arguments, ctx, scope);
                sets = units is null || units.Count > 10
                    ? null
                    : [.. Enumerable.Range(0, 1 << units.Count).Select(mask => units.Where((_, i) => (mask & (1 << i)) != 0).ToList())];
                break;
            }
            case GroupingSetsGroupingSpecification groupingSets:
            {
                sets = [];
                foreach (var item in groupingSets.Sets)
                {
                    var cols = item switch
                    {
                        GrandTotalGroupingSpecification => [],
                        CompositeGroupingSpecification composite => ResolveColumnUnits(composite.Items, ctx, scope),
                        _ => ResolveColumnUnits([item], ctx, scope),
                    };
                    if (cols is null)
                    {
                        return null;
                    }

                    sets.Add(cols);
                }

                break;
            }
            default:
                return null;
        }

        if (sets is null || sets.Count == 0
            || sets.Select(s => string.Join(',', s.Select(c => c.Value).OrderBy(v => v))).Distinct().Count() != sets.Count)
        {
            return null;
        }

        return EquatableList.From(sets.Select(s => EquatableList.From(s)));
    }

    private static List<ColRefId>? ResolveColumnUnits(IEnumerable<GroupingSpecification> items, AlgebrizerContext ctx, BindScope scope)
    {
        var cols = new List<ColRefId>();
        foreach (var item in items)
        {
            if (item is not ExpressionGroupingSpecification { Expression: var expression }
                || BindScalar(expression, ctx, scope) is not ScaColRef colRef
                || cols.Contains(colRef.ColRef))
            {
                return null;
            }

            cols.Add(colRef.ColRef);
        }

        return cols;
    }

    private static void BindGroupingSpecification(
        GroupingSpecification gs,
        AlgebrizerContext ctx,
        BindScope scope,
        List<ColRefId> groupByCols,
        HashSet<ColRefId> seenGb,
        List<ProjectAssignment> preAssigns,
        ref bool hasGroupingSets)
    {
        switch (gs)
        {
            case ExpressionGroupingSpecification exprGs:
            {
                var boundGb = BindScalar(exprGs.Expression, ctx, scope);
                ColRefId gbCol;
                if (boundGb is ScaColRef colRef)
                {
                    gbCol = colRef.ColRef;
                }
                else
                {
                    var gbType = ScalarTypeBinder.InferType(boundGb, ctx.ColRefs, ctx.Catalog);
                    gbCol = ctx.ColRefs.AllocateComputed($"gb{groupByCols.Count}", gbType, isNullable: true, boundGb);
                    preAssigns.Add(new ProjectAssignment(gbCol, boundGb));
                }

                if (seenGb.Add(gbCol))
                {
                    groupByCols.Add(gbCol);
                }

                break;
            }
            case RollupGroupingSpecification rollup:
                hasGroupingSets = true;
                foreach (var arg in rollup.Arguments)
                {
                    BindGroupingSpecification(arg, ctx, scope, groupByCols, seenGb, preAssigns, ref hasGroupingSets);
                }

                break;
            case CubeGroupingSpecification cube:
                hasGroupingSets = true;
                foreach (var arg in cube.Arguments)
                {
                    BindGroupingSpecification(arg, ctx, scope, groupByCols, seenGb, preAssigns, ref hasGroupingSets);
                }

                break;
            case GroupingSetsGroupingSpecification sets:
                hasGroupingSets = true;
                foreach (var item in sets.Sets)
                {
                    BindGroupingSpecification(item, ctx, scope, groupByCols, seenGb, preAssigns, ref hasGroupingSets);
                }

                break;
            case CompositeGroupingSpecification comp:
                foreach (var item in comp.Items)
                {
                    BindGroupingSpecification(item, ctx, scope, groupByCols, seenGb, preAssigns, ref hasGroupingSets);
                }

                break;
        }
    }

    private static SqlType? InferWindowOutputType(FunctionCall winCall, AlgebrizerContext ctx, BindScope scope)
    {
        var name = winCall.FunctionName.Value;
        if (IsRankingWindowFunction(name))
        {
            return name.Equals("PERCENT_RANK", StringComparison.OrdinalIgnoreCase)
                || name.Equals("CUME_DIST", StringComparison.OrdinalIgnoreCase)
                ? new SqlType(SqlTypeCategory.Float)
                : new SqlType(SqlTypeCategory.BigInt);
        }

        if (AggregateFunctions.Names.Contains(name))
        {
            var arg = winCall.Parameters.Count > 0 ? BindScalar(winCall.Parameters[0], ctx, scope) : null;
            return ScalarTypeBinder.InferType(new ScaAggFunc(name, arg, winCall.UniqueRowFilter == UniqueRowFilter.Distinct), ctx.ColRefs, ctx.Catalog);
        }

        if ((name.Equals("LAG", StringComparison.OrdinalIgnoreCase)
                || name.Equals("LEAD", StringComparison.OrdinalIgnoreCase)
                || name.Equals("FIRST_VALUE", StringComparison.OrdinalIgnoreCase)
                || name.Equals("LAST_VALUE", StringComparison.OrdinalIgnoreCase))
            && winCall.Parameters.Count > 0)
        {
            var valType = ScalarTypeBinder.InferType(BindScalar(winCall.Parameters[0], ctx, scope), ctx.ColRefs, ctx.Catalog);
            if (winCall.Parameters.Count >= 3 && (name.Equals("LAG", StringComparison.OrdinalIgnoreCase) || name.Equals("LEAD", StringComparison.OrdinalIgnoreCase)))
            {
                var defType = ScalarTypeBinder.InferType(BindScalar(winCall.Parameters[2], ctx, scope), ctx.ColRefs, ctx.Catalog);
                return ExpressionTypeInferencer.MergeBranchTypes([valType, defType]) ?? valType ?? defType;
            }

            return valType;
        }

        return new SqlType(SqlTypeCategory.BigInt);
    }

    private static bool ContainsUnsupported(ScalarOp expr) => expr switch
    {
        ScaUnsupported => true,
        ScaConvert cv => ContainsUnsupported(cv.Child),
        ScaCollate col => ContainsUnsupported(col.Child),
        ScaIsNull isNull => ContainsUnsupported(isNull.Child),
        ScaComp cmp => ContainsUnsupported(cmp.Left) || ContainsUnsupported(cmp.Right),
        ScaArithmetic ar => ContainsUnsupported(ar.Left) || ContainsUnsupported(ar.Right),
        ScaLogical log => log.Children.Any(ContainsUnsupported),
        ScaIntrinsic fn => fn.Arguments.Any(ContainsUnsupported),
        ScaCase cs => cs.Branches.Any(b => ContainsUnsupported(b.When) || ContainsUnsupported(b.Then))
            || (cs.Else is not null && ContainsUnsupported(cs.Else)),
        ScaAggFunc agg => agg.Argument is not null && ContainsUnsupported(agg.Argument),
        ScaInList inl => ContainsUnsupported(inl.Column) || inl.Values.Any(ContainsUnsupported),
        ScaLike lk => ContainsUnsupported(lk.Column) || ContainsUnsupported(lk.Pattern),
        ScaBetween btw => ContainsUnsupported(btw.Column) || ContainsUnsupported(btw.Low) || ContainsUnsupported(btw.High),
        _ => false,
    };

    internal static NamedTableReference? TargetInFromClause(FromClause fromClause, TableReference target)
    {
        var (targetAlias, targetName) = ExtractTargetIdentifiers(target);
        var named = fromClause.TableReferences.SelectMany(NamedReferences).ToList();
        var wanted = targetAlias ?? targetName;
        return named.Find(n => string.Equals(SchemaObjectNameHelper.AliasOf(n), wanted, StringComparison.OrdinalIgnoreCase))
            ?? named.Find(n => TableRefMatchesTarget(n, targetAlias, targetName));
    }

    private static IEnumerable<NamedTableReference> NamedReferences(TableReference reference) => reference switch
    {
        JoinParenthesisTableReference p => NamedReferences(p.Join),
        QualifiedJoin qj => NamedReferences(qj.FirstTableReference).Concat(NamedReferences(qj.SecondTableReference)),
        UnqualifiedJoin uj => NamedReferences(uj.FirstTableReference).Concat(NamedReferences(uj.SecondTableReference)),
        NamedTableReference n => [n],
        _ => [],
    };

    private static bool FromClauseContainsTarget(FromClause fromClause, TableReference target)
    {
        var (targetAlias, targetName) = ExtractTargetIdentifiers(target);
        return fromClause.TableReferences.Any(tr => TableRefMatchesTarget(tr, targetAlias, targetName));
    }

    private static bool TableRefMatchesTarget(TableReference tr, string? targetAlias, string? targetName) => tr switch
    {
        JoinParenthesisTableReference p => TableRefMatchesTarget(p.Join, targetAlias, targetName),
        QualifiedJoin qj => TableRefMatchesTarget(qj.FirstTableReference, targetAlias, targetName)
            || TableRefMatchesTarget(qj.SecondTableReference, targetAlias, targetName),
        NamedTableReference n => MatchesTableNames(
            n.Alias?.Value,
            SchemaObjectNameHelper.Qualify(n.SchemaObject),
            n.SchemaObject.BaseIdentifier.Value,
            targetAlias,
            targetName),
        VariableTableReference v => MatchesTableNames(v.Alias?.Value, v.Variable?.Name, v.Variable?.Name, targetAlias, targetName),
        _ => false,
    };

    private static bool MatchesTableNames(
        string? alias,
        string? qualified,
        string? baseName,
        string? targetAlias,
        string? targetName)
    {
        if (targetAlias is not null
            && (string.Equals(alias, targetAlias, StringComparison.OrdinalIgnoreCase)
                || string.Equals(qualified, targetAlias, StringComparison.OrdinalIgnoreCase)
                || string.Equals(baseName, targetAlias, StringComparison.OrdinalIgnoreCase)))
        {
            return true;
        }

        if (targetName is not null
            && (string.Equals(alias, targetName, StringComparison.OrdinalIgnoreCase)
                || string.Equals(qualified, targetName, StringComparison.OrdinalIgnoreCase)
                || string.Equals(baseName, targetName, StringComparison.OrdinalIgnoreCase)))
        {
            return true;
        }

        return false;
    }

    private static (string? Alias, string? Name) ExtractTargetIdentifiers(TableReference target) => target switch
    {
        NamedTableReference n => (
            SchemaObjectNameHelper.AliasOf(n),
            n.SchemaObject.SchemaIdentifier is not null ? SchemaObjectNameHelper.Qualify(n.SchemaObject) : n.SchemaObject.BaseIdentifier.Value),
        VariableTableReference v => (v.Alias?.Value ?? v.Variable?.Name, v.Variable?.Name),
        _ => (null, null),
    };
}
