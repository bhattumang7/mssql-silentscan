using SilentScan.Core.Catalog;
using SilentScan.Core.Optimizer.Algebrizer;
using SilentScan.Core.Optimizer.Cardinality;
using SilentScan.Core.Optimizer.Cascades;
using SilentScan.Core.Optimizer.Costing;
using SilentScan.Core.Optimizer.Engine.Cardinality;
using SilentScan.Core.Optimizer.Ir;
using SilentScan.Core.Rules;
using SilentScan.Core.TypeInference;

namespace SilentScan.Core.Optimizer.Engine.Rules;

public readonly record struct SeekPredicates(ScalarOp SeekPred, ScalarOp? ResidualPred);

public readonly record struct SeekEstimates(double TotalRows, double SeekRows, double OutRows, int AvgRowBytes, double TablePages);

public readonly record struct SeekPlanContext(bool Parallel, CostModelContext Ctx, ColRefTable ColRefs);

internal static class EngineAccessHelper
{
    public static bool IsBTreeIndex(CatalogIndex index) =>
        !index.IsDisabled && !index.IsColumnstore && !index.IsXmlIndex && !index.IsSpatialIndex
        && !index.IsJsonIndex && !index.IsVectorIndex && !index.IsHash;

    public static bool IsScanAllowedByHints(CatalogIndex index, LogGetTableHints? hints) =>
        hints?.Resolved is { Heap: true, Indexes.Count: 0 } ? index.IsClustered : IsIndexAllowedByHints(index, hints);

    public static bool IsIndexAllowedByHints(CatalogIndex index, LogGetTableHints? hints)
    {
        if (hints?.Resolved is { } resolved)
        {
            return resolved.Indexes.Contains(index);
        }

        if (hints?.ForcedIndexes is not { Count: > 0 } forced)
        {
            return true;
        }

        return index.Name is not null && forced.Any(f => string.Equals(f, index.Name, StringComparison.OrdinalIgnoreCase));
    }

    public static double EstimateTablePages(CatalogTable table, double rows) =>
        table.DataPageCount is > 0
            ? table.DataPageCount.Value
            : Math.Max(1.0, Math.Ceiling(rows / 100.0));

    public static double EstimateIndexPages(CatalogTable table, CatalogIndex index, double tablePages)
    {
        if (index.PageCount is > 0)
        {
            return index.PageCount.Value;
        }

        return index.IsClustered ? tablePages : Math.Max(1.0, Math.Ceiling(tablePages * 0.25));
    }

    public static EquatableList<ColRefSortKey> GetIndexOrder(CatalogIndex index, IReadOnlyList<ColumnBinding> bindings)
    {
        var keys = new List<ColRefSortKey>(index.KeyColumns.Count);
        for (var i = 0; i < index.KeyColumns.Count; i++)
        {
            var colName = index.KeyColumns[i];
            var binding = bindings.Where(b => string.Equals(b.ColumnName, colName, StringComparison.OrdinalIgnoreCase)).Take(1).ToList();
            if (binding.Count == 0)
            {
                break;
            }


            var desc = i < index.KeyColumnIsDescending.Count && index.KeyColumnIsDescending[i];
            keys.Add(new ColRefSortKey(binding[0].ColRef, desc));
        }

        return EquatableList.From(keys);
    }

    public static HashSet<string> GetAvailableColumns(CatalogTable table, CatalogIndex index)
    {
        var available = new HashSet<string>(index.KeyColumns, StringComparer.OrdinalIgnoreCase);
        foreach (var inc in index.IncludedColumns)
        {
            available.Add(inc);
        }

        var clustered = table.Indexes.FirstOrDefault(i => i.IsClustered && !i.IsDisabled);
        if (clustered is not null)
        {
            foreach (var pkCol in clustered.KeyColumns)
            {
                available.Add(pkCol);
            }
        }

        return available;
    }

    public static bool IndexCovers(CatalogTable table, CatalogIndex index, IReadOnlyList<ColRefId> requiredCols, ColRefTable colRefs)
    {
        if (requiredCols.Count == 0 || index.IsClustered)
        {
            return true;
        }

        var available = GetAvailableColumns(table, index);
        foreach (var colId in requiredCols)
        {
            var name = colRefs.Get(colId).BaseColumnName;
            if (name is not null && !available.Contains(name))
            {
                return false;
            }
        }

        return true;
    }

    public static bool HasPlanAffectingImplicitConvertOnSeekKeys(
        CatalogIndex index,
        ScalarOp seekPred,
        IReadOnlyList<ColumnBinding> bindings,
        ColRefTable colRefs,
        int? compatibilityLevel,
        DatabaseCatalog? catalog)
    {
        return index.KeyColumns.Any(keyColName => bindings.Where(b => string.Equals(b.ColumnName, keyColName, StringComparison.OrdinalIgnoreCase) && ScalarTypeBinder.HasPlanAffectingImplicitConvertOnColumn(seekPred, b.ColRef, colRefs, compatibilityLevel, catalog)).Any());
    }

    public static ColRefSet ExtractEqualityBoundColumns(ScalarOp predicate, ColRefSet validCols)
    {
        var bound = ColRefSet.Empty;
        foreach (var conjunct in FlattenConjuncts(predicate))
        {
            switch (conjunct)
            {
                case ScaIsNull { IsNotNull: false, Child: ScaColRef isNullCol } when validCols.Contains(isNullCol.ColRef):
                    bound = bound.Add(isNullCol.ColRef);
                    break;
                case ScaComp { Operator: ComparisonOperator.Equal, Left: ScaColRef lCol, Right: var r }
                    when validCols.Contains(lCol.ColRef) && IsExternalValue(r, validCols):
                    bound = bound.Add(lCol.ColRef);
                    break;
                case ScaComp { Operator: ComparisonOperator.Equal, Left: var l, Right: ScaColRef rCol }
                    when validCols.Contains(rCol.ColRef) && IsExternalValue(l, validCols):
                    bound = bound.Add(rCol.ColRef);
                    break;
            }
        }

        return bound;
    }

    public static RelGet? FindBaseGet(EngineGroup group) => FindBaseGetWithFilter(group).Get;

    public static (RelGet? Get, ScalarOp? Filter) FindBaseGetWithFilter(EngineGroup group)
    {
        foreach (var op in group.Expressions.Select(expr => expr.Op))
        {
            RelOp? cur = op;
            var filters = new List<ScalarOp>();
            while (cur is not null)
            {
                if (cur is RelGet g)
                {
                    var combined = filters.Count switch
                    {
                        0 => null,
                        1 => filters[0],
                        _ => new ScaLogical(LogicalBoolOp.And, EquatableList.From(filters)),
                    };
                    return (g, combined);
                }

                if (cur is RelSelect s)
                {
                    filters.Add(s.Predicate);
                    cur = s.Child;
                }
                else if (cur is RelProject p)
                {
                    cur = p.Child;
                }
                else
                {
                    cur = null;
                }
            }
        }

        return (null, null);
    }

    public static PhysicalPlanNode BuildIndexSeekPlan(
        CatalogTable table,
        CatalogIndex index,
        IReadOnlyList<ColRefId> requiredCols,
        SeekPredicates predicates,
        SeekEstimates estimates,
        SeekPlanContext planContext)
    {
        var (seekPred, residualPred) = predicates;
        var (totalRows, seekRows, outRows, avgRowBytes, tablePages) = estimates;
        var (parallel, ctx, colRefs) = planContext;

        var idxPages = EstimateIndexPages(table, index, tablePages);
        var seekCost = OperatorCostModel.CostRangeScanOrSeek(seekRows, totalRows, idxPages, isSeek: true, ctx);
        var covers = IndexCovers(table, index, requiredCols, colRefs);
        var seekKind = index.IsClustered ? PhysicalOperatorKind.ClusteredIndexSeek : PhysicalOperatorKind.IndexSeek;
        var seekDesc = $"{(index.IsClustered ? "Clustered Index Seek" : "Index Seek")} ({index.Name ?? table.QualifiedName})";
        var seekFilterPred = EngineCardinalityBridge.ToFilterPredicate(seekPred, colRefs);
        var resFilterPred = residualPred is not null ? EngineCardinalityBridge.ToFilterPredicate(residualPred, colRefs) : null;

        var seekNode = new PhysicalPlanNode(
            seekKind,
            seekDesc,
            residualPred is null ? outRows : seekRows,
            avgRowBytes,
            seekCost,
            [],
            new PhysicalPlanMetadata(table, index)
            {
                IsSeek = true,
                SeekPredicate = seekFilterPred,
                ResidualPredicate = covers ? resFilterPred : null,
                ResidualCoveredByIndex = covers,
            })
        {
            IsParallel = parallel,
        };

        if (covers)
        {
            if (residualPred is not null)
            {
                var resCost = OperatorCostModel.CostFilter(seekNode.Cost, seekRows, ctx, outputRows: outRows);
                seekNode = seekNode with
                {
                    EstimatedRows = outRows,
                    Cost = resCost,
                };
            }

            return seekNode;
        }

        var lookupCost = OperatorCostModel.CostKeyOrRidLookup(seekRows, tablePages, isOrdered: false, ctx);
        var lookupNode = CreateLookupNode(table, seekRows, avgRowBytes, lookupCost);

        var nlCost = OperatorCostModel.CostNestedLoopsJoin(
            new JoinChildInput(seekNode.Cost, seekRows, avgRowBytes),
            lookupCost,
            ctx);
        if (residualPred is not null)
        {
            nlCost = OperatorCostModel.CostFilter(nlCost, seekRows, ctx, outputRows: outRows);
        }

        return new PhysicalPlanNode(
            PhysicalOperatorKind.NestedLoopsJoin,
            "Nested Loops (Inner Join)",
            outRows,
            avgRowBytes,
            nlCost,
            [seekNode, lookupNode],
            new PhysicalPlanMetadata(table, index, JoinKind.Inner) { ResidualPredicate = resFilterPred })
        {
            IsParallel = parallel,
        };
    }

    public static OperatorCost CombineConcatCosts(IReadOnlyList<PhysicalPlanNode> children, bool isMergeConcat, double estimatedRows, int dop)
    {
        var subtreeSum = 0.0;
        var ioSum = 0.0;
        var grantMax = 0.0;
        var spillSum = 0.0;
        foreach (var childCost in children.Select(c => c.Cost))
        {
            subtreeSum += childCost.SubtreeCost;
            ioSum += childCost.EffectiveSubtreeIoCost;
            grantMax = Math.Max(grantMax, childCost.MemoryGrantKb);
            spillSum += childCost.SpillIoCost;
        }

        var localCpu = isMergeConcat
            ? CostConstants.ComputeScalarCpuPerRow + (Math.Max(1.0, estimatedRows) * 1e-7)
            : children.Sum(c => c.EstimatedRows) * CostConstants.ComputeScalarCpuPerRow / Math.Max(1, dop);
        return new OperatorCost(0.0, localCpu, subtreeSum + localCpu, grantMax, spillSum, 0.0, ioSum);
    }

    public static bool CanJoinColumnsSeek(
        ColRefId innerCol,
        ColRefId outerCol,
        ColRefTable colRefs,
        int compatibilityLevel)
    {
        var innerType = colRefs.Get(innerCol).Type;
        var outerType = colRefs.Get(outerCol).Type;
        if (innerType is null || outerType is null)
        {
            return true;
        }

        var outcome = ConversionModel.Compare(innerType, outerType, innerType.Collation, compatibilityLevel);
        return outcome is not { ImplicitConversionFails: true }
            and not { ColumnConverted: true, Decision.KeepsSeek: false };
    }

    public static double ResolveHashJoinProbeRowGoal(
        JoinKind kind,
        double probeRows,
        double outputRows,
        double rowGoal,
        JoinWithoutResidualEstimate? withoutResidual = null,
        int? bitmapExponent = null)
    {
        var joinType = RowGoalModel.EngineJoinType(kind);
        var outputCard = Math.Max(1.0, outputRows);
        var cards = RowGoalModel.CalcCardWithoutResidualPredicate(joinType, outputCard, outputCard, bitmapExponent, withoutResidual);
        var goals = RowGoalModel.CalculateHashJoinProbeRowGoals(joinType, outputCard, outputCard, bitmapExponent, rowGoal, probeRows, cards, 0.0);
        return goals.ProbeRowGoal ?? 0.0;
    }

    public static HashJoinRowGoal ResolveHashJoinRowGoal(
        JoinKind kind,
        double probeRows,
        double outputRows,
        double rowGoal,
        JoinWithoutResidualEstimate? withoutResidual = null,
        int? bitmapExponent = null)
    {
        var joinType = RowGoalModel.EngineJoinType(kind);
        var outputCard = Math.Max(1.0, outputRows);
        var cards = RowGoalModel.CalcCardWithoutResidualPredicate(joinType, outputCard, outputCard, bitmapExponent, withoutResidual);
        var goals = RowGoalModel.CalculateHashJoinProbeRowGoals(joinType, outputCard, outputCard, bitmapExponent, rowGoal, probeRows, cards, 0.0);
        var needed = CorrelatedExecutionModel.Handle(cards.C + CorrelatedExecutionModel.Handle(cards.B + cards.A));
        return new HashJoinRowGoal(rowGoal, goals.RowsPerOutput, needed);
    }

    public static HashJoinOptions UnderRowGoal(
        HashJoinOptions options,
        double probeRows,
        double outputRows,
        double rowGoal)
    {
        if (rowGoal <= 0.0)
        {
            return options;
        }

        return options with
        {
            RowGoal = ResolveHashJoinRowGoal(options.Kind, probeRows, outputRows, rowGoal, options.WithoutResidual, options.BitmapExponent),
        };
    }

    public static bool HasResidual(RelJoin join, List<JoinColPredicate> eqPreds) =>
        join.ResidualPredicate is not null || eqPreds.Count != join.Predicates.Count;

    public static JoinWithoutResidualEstimate EstimateWithoutResidual(
        RelJoin join,
        List<JoinColPredicate> eqPreds,
        EngineGroup left,
        EngineGroup right,
        EngineRuleContext context)
    {
        var keysOnly = join with { Predicates = EquatableList.From(eqPreds), ResidualPredicate = null };

        double Estimate(JoinKind kind) => JoinCeCalculator.EstimateJoin(
            left.Stats,
            right.Stats,
            keysOnly with { Kind = kind },
            context.Memo.ColRefs,
            context.CeOptions,
            left.Properties,
            right.Properties).EstimatedRows;

        var output = Estimate(join.Kind);
        var leftAnti = join.Kind switch
        {
            JoinKind.LeftOuter or JoinKind.FullOuter => Estimate(JoinKind.LeftAntiSemi),
            JoinKind.LeftAntiSemi => output,
            _ => 0.0,
        };
        var rightAnti = join.Kind switch
        {
            JoinKind.RightOuter or JoinKind.FullOuter => Estimate(JoinKind.RightAntiSemi),
            JoinKind.RightAntiSemi => output,
            _ => 0.0,
        };
        return new JoinWithoutResidualEstimate(output, leftAnti, rightAnti);
    }

    public static bool HasColumnstoreAccess(EngineGroup group) =>
        group.SingleTable is { Indexes: { } idxs } && idxs.Any(i => i.IsColumnstore && !i.IsDisabled);

    public static (ScalarOp? SeekPred, ScalarOp? ResidualPred, ColRefSet EqualityBound) SplitSargablePredicate(
        CatalogIndex index,
        ScalarOp predicate,
        IReadOnlyList<ColumnBinding> bindings,
        ColRefTable? colRefs = null,
        int? compatibilityLevel = null,
        int? pointProductCap = null)
    {
        var conjuncts = FlattenConjuncts(predicate);
        var seekList = new List<ScalarOp>();
        var residualList = new List<ScalarOp>();
        var eqBound = ColRefSet.Empty;
        var used = new HashSet<int>();

        var colMap = new Dictionary<string, ColRefId>(StringComparer.OrdinalIgnoreCase);
        var tableCols = ColRefSet.Empty;
        foreach (var b in bindings)
        {
            colMap[b.ColumnName] = b.ColRef;
            tableCols = tableCols.Add(b.ColRef);
        }

        var colCandidates = new Dictionary<string, (KeyColumnPredicate Predicate, List<(int Index, bool IsSingleEq, bool NeedsResidual)> Matches)>(StringComparer.OrdinalIgnoreCase);

        foreach (var keyColName in index.KeyColumns)
        {
            if (!colMap.TryGetValue(keyColName, out var keyColRef) || colCandidates.ContainsKey(keyColName))
            {
                continue;
            }

            var eqMatches = new List<(int Index, bool IsSingleEq, bool NeedsResidual, int PointCount)>();
            for (var i = 0; i < conjuncts.Count; i++)
            {
                if (IsEqualityOrInOnCol(conjuncts[i], new SeekColumnScope(keyColRef, tableCols, colRefs, compatibilityLevel), out var isSingleEq, out var needsResidual, out var pointCount))
                {
                    eqMatches.Add((i, isSingleEq, needsResidual, pointCount));
                }
            }

            if (eqMatches.Count > 0)
            {
                var isEq = eqMatches.Any(m => m.IsSingleEq);
                var colPoints = isEq ? 1 : eqMatches.Where(m => !m.IsSingleEq).Select(m => m.PointCount).DefaultIfEmpty(1).Max();
                colCandidates[keyColName] = (
                    new KeyColumnPredicate(isEq ? KeyPredicateClass.Equality : KeyPredicateClass.Points, colPoints),
                    [.. eqMatches.Select(m => (m.Index, m.IsSingleEq, m.NeedsResidual))]);
                continue;
            }

            var rangeMatches = new List<(int Index, bool IsSingleEq, bool NeedsResidual)>();
            for (var i = 0; i < conjuncts.Count; i++)
            {
                if (IsRangeOnCol(conjuncts[i], keyColRef, tableCols, colRefs, compatibilityLevel, out var needsResidual))
                {
                    rangeMatches.Add((i, false, needsResidual));
                }
            }

            if (rangeMatches.Count > 0)
            {
                colCandidates[keyColName] = (new KeyColumnPredicate(KeyPredicateClass.Range, 0), rangeMatches);
            }
        }

        var walk = SeekPrefixWalker.Walk(
            index,
            col => colCandidates.TryGetValue(col, out var candidate) ? candidate.Predicate : default,
            pointProductCap: pointProductCap ?? SeekPrefixWalker.PointProductCap);

        foreach (var ordinal in walk.Accepted)
        {
            var keyColName = index.KeyColumns[ordinal];
            if (!colMap.TryGetValue(keyColName, out var keyColRef) || !colCandidates.TryGetValue(keyColName, out var candidate))
            {
                continue;
            }

            foreach (var match in candidate.Matches)
            {
                if (used.Contains(match.Index))
                {
                    continue;
                }

                seekList.Add(conjuncts[match.Index]);
                if (!match.NeedsResidual)
                {
                    used.Add(match.Index);
                }

                if (match.IsSingleEq)
                {
                    eqBound = eqBound.Add(keyColRef);
                }
            }
        }

        for (var i = 0; i < conjuncts.Count; i++)
        {
            if (!used.Contains(i))
            {
                residualList.Add(conjuncts[i]);
            }
        }

        return (CombineConjuncts(seekList), CombineConjuncts(residualList), eqBound);
    }

    internal static PhysicalPlanNode CreateLookupNode(CatalogTable table, double rows, int avgRowBytes, OperatorCost lookupCost)
    {
        var hasClustered = table.Indexes.Any(i => i.IsClustered);
        var label = hasClustered ? $"Key Lookup ({table.QualifiedName})" : $"RID Lookup ({table.QualifiedName})";
        return new PhysicalPlanNode(
            PhysicalOperatorKind.KeyLookup,
            label,
            rows,
            avgRowBytes,
            lookupCost,
            [],
            new PhysicalPlanMetadata(table));
    }

    private readonly record struct SeekColumnScope(ColRefId ColRef, ColRefSet TableCols, ColRefTable? ColRefs, int? CompatibilityLevel);

    private static bool IsEqualityOrInOnCol(
        ScalarOp pred,
        SeekColumnScope scope,
        out bool isSingleEquality,
        out bool needsResidual,
        out int pointCount)
    {
        var (colRef, tableCols, colRefs, compatibilityLevel) = scope;

        needsResidual = false;
        switch (pred)
        {
            case ScaIsNull { IsNotNull: false } isNull when UnwrapColRef(isNull.Child, colRef, out _):
                isSingleEquality = true;
                pointCount = 1;
                return true;

            case ScaComp { Operator: ComparisonOperator.Equal } cmp:
                if (IsSargableComparisonSides(cmp.Left, cmp.Right, colRef, tableCols, colRefs, compatibilityLevel, out needsResidual)
                    || IsSargableComparisonSides(cmp.Right, cmp.Left, colRef, tableCols, colRefs, compatibilityLevel, out needsResidual))
                {
                    if (needsResidual)
                    {
                        break;
                    }

                    isSingleEquality = true;
                    pointCount = 1;
                    return true;
                }

                break;

            case ScaInList { IsNot: false, Values.Count: >= 1 } inList
                when inList.Values.All(v => IsExternalValue(v, tableCols)
                    && UnwrapSeekColumn(inList.Column, colRef, colRefs, colRefs is not null ? ScalarTypeBinder.InferType(v, colRefs) : null, compatibilityLevel, out _)):
                UnwrapSeekColumn(inList.Column, colRef, colRefs, colRefs is not null ? ScalarTypeBinder.InferType(inList.Values[0], colRefs) : null, compatibilityLevel, out needsResidual);
                isSingleEquality = inList.Values.Count == 1 && !needsResidual;
                pointCount = inList.Values.Count;
                return true;

            case ScaLogical { Operator: LogicalBoolOp.Or, Children.Count: >= 2 } orPred:
            {
                var allEqConstOnSameCol = true;
                foreach (var arm in orPred.Children)
                {
                    if (arm is not ScaComp { Operator: ComparisonOperator.Equal } armCmp
                        || !((armCmp.Left is ScaConst && IsSargableComparisonSides(armCmp.Right, armCmp.Left, colRef, tableCols, colRefs, compatibilityLevel, out var armResidual1) && !armResidual1)
                            || (armCmp.Right is ScaConst && IsSargableComparisonSides(armCmp.Left, armCmp.Right, colRef, tableCols, colRefs, compatibilityLevel, out var armResidual2) && !armResidual2)))
                    {
                        allEqConstOnSameCol = false;
                        break;
                    }
                }

                if (allEqConstOnSameCol)
                {
                    isSingleEquality = false;
                    needsResidual = false;
                    pointCount = orPred.Children.Count;
                    return true;
                }

                break;
            }
        }

        isSingleEquality = false;
        pointCount = 0;
        return false;
    }

    private static bool IsRangeOnCol(
        ScalarOp pred,
        ColRefId colRef,
        ColRefSet tableCols,
        ColRefTable? colRefs,
        int? compatibilityLevel,
        out bool needsResidual)
    {
        needsResidual = false;
        switch (pred)
        {
            case ScaComp { Operator: not ComparisonOperator.NotEqual } cmp:
                return IsSargableComparisonSides(cmp.Left, cmp.Right, colRef, tableCols, colRefs, compatibilityLevel, out needsResidual)
                    || IsSargableComparisonSides(cmp.Right, cmp.Left, colRef, tableCols, colRefs, compatibilityLevel, out needsResidual);

            case ScaBetween { IsNot: false } btw
                when IsExternalValue(btw.Low, tableCols)
                && IsExternalValue(btw.High, tableCols)
                && UnwrapSeekColumn(btw.Column, colRef, colRefs, colRefs is not null ? ScalarTypeBinder.InferType(btw.Low, colRefs) : null, compatibilityLevel, out var lowResidual)
                && UnwrapSeekColumn(btw.Column, colRef, colRefs, colRefs is not null ? ScalarTypeBinder.InferType(btw.High, colRefs) : null, compatibilityLevel, out var highResidual):
                needsResidual = lowResidual || highResidual;
                return true;

            case ScaIsNull { IsNotNull: true } isNotNull when UnwrapColRef(isNotNull.Child, colRef, out _):
                return true;

            case ScaLike { IsNot: false } lk
                when UnwrapSeekColumn(lk.Column, colRef, colRefs, colRefs is not null ? ScalarTypeBinder.InferType(lk.Pattern, colRefs) : null, compatibilityLevel, out _, new LikeUse(true, lk.Pattern is ScaConst))
                && IsSeekableLikePattern(lk.Pattern, lk.Escape, tableCols, colRefs?.Get(colRef).Type):
                needsResidual = true;
                return true;

            default:
                return false;
        }
    }

    private static bool IsSargableComparisonSides(
        ScalarOp colSide,
        ScalarOp otherSide,
        ColRefId colRef,
        ColRefSet tableCols,
        ColRefTable? colRefs,
        int? compatibilityLevel,
        out bool needsResidual)
    {
        needsResidual = false;
        if (!IsExternalValue(otherSide, tableCols))
        {
            return false;
        }

        var otherType = colRefs is not null ? ScalarTypeBinder.InferType(otherSide, colRefs) : null;
        return UnwrapSeekColumn(colSide, colRef, colRefs, otherType, compatibilityLevel, out needsResidual);
    }

    private readonly record struct LikeUse(bool IsLike = false, bool IsPatternLiteral = false);

    private static bool UnwrapSeekColumn(
        ScalarOp expr,
        ColRefId targetCol,
        ColRefTable? colRefs,
        SqlType? otherType,
        int? compatibilityLevel,
        out bool needsResidual,
        LikeUse likeUse = default)
    {
        var (isLike, isPatternLiteral) = likeUse;

        needsResidual = false;
        if (expr is ScaColRef c)
        {
            if (c.ColRef != targetCol)
            {
                return false;
            }

            if (colRefs is not null && otherType is not null)
            {
                var colType = colRefs.Get(targetCol).Type;
                if (colType is not null && (colType.Category != otherType.Category || colType.IsMax != otherType.IsMax || HasDifferentCollation(colType, otherType)))
                {
                    var dominantCollation = colType.IsStringFamily && otherType.IsStringFamily
                        ? TypeInference.ExpressionTypeInferencer.DominantCollation(colType.Collation, otherType.Collation)
                        : colType.Collation;
                    var outcome = ConversionModel.Compare(colType, otherType, dominantCollation, compatibilityLevel);
                    if (outcome is { ColumnConverted: true, Decision.KeepsSeek: false }
                        || outcome is { ImplicitConversionFails: true })
                    {
                        return false;
                    }

                    if (isLike && !isPatternLiteral && outcome is { ColumnConverted: true, Decision.Seek: ConvertSeek.Dynamic })
                    {
                        return false;
                    }

                    if (outcome is { ColumnConverted: true, Decision.Seek: ConvertSeek.Dynamic }
                        || outcome is { Decision.NeedsRuntimeRange: true })
                    {
                        needsResidual = true;
                    }
                }
            }

            return true;
        }

        if (expr is ScaCollate coll)
        {
            var collateNeedsResidual = false;
            if (colRefs is not null)
            {
                var colType = colRefs.Get(targetCol).Type;
                if (colType?.Collation is not null)
                {
                    var applied = new Collation(coll.CollationName, CollationSource.ExplicitCollateClause);
                    var outcome = ConversionModel.Compare(colType, otherType ?? colType, applied, compatibilityLevel);
                    if (outcome is { ImplicitConversionFails: true } or { Decision.KeepsSeek: false })
                    {
                        return false;
                    }

                    if (outcome is { Decision.Seek: ConvertSeek.Dynamic })
                    {
                        collateNeedsResidual = true;
                    }
                }
            }

            var unwrapped = UnwrapSeekColumn(coll.Child, targetCol, colRefs, otherType, compatibilityLevel, out var innerResidual, new LikeUse(isLike, isPatternLiteral));
            needsResidual = collateNeedsResidual || innerResidual;
            return unwrapped;
        }

        if (expr is ScaConvert cv && cv.Child is ScaColRef innerCol && innerCol.ColRef == targetCol)
        {
            if (isLike)
            {
                return false;
            }

            if (colRefs is not null)
            {
                var colType = colRefs.Get(targetCol).Type;
                if (colType is not null)
                {
                    if (!cv.IsImplicit)
                    {
                        var explicitDecision = ConversionModel.ExplicitCompare(colType, cv.TargetType, otherType, compatibilityLevel);
                        if (explicitDecision is not { KeepsSeek: true })
                        {
                            return false;
                        }

                        needsResidual = explicitDecision.Value.NeedsRuntimeRange || explicitDecision.Value.Seek == ConvertSeek.Dynamic;
                        return true;
                    }

                    var compareTarget = otherType ?? cv.TargetType;
                    var dominantCollation = colType.IsStringFamily && compareTarget.IsStringFamily
                        ? TypeInference.ExpressionTypeInferencer.DominantCollation(colType.Collation, compareTarget.Collation)
                        : colType.Collation;
                    var outcome = ConversionModel.Compare(colType, compareTarget, dominantCollation, compatibilityLevel);
                    if (outcome is { ImplicitConversionFails: true } or { ColumnConverted: true, Decision.KeepsSeek: false })
                    {
                        return false;
                    }

                    needsResidual = outcome is { ColumnConverted: true, Decision.Seek: ConvertSeek.Dynamic }
                        || outcome is { Decision.NeedsRuntimeRange: true };
                    return true;
                }
            }

            return cv.IsImplicit;
        }

        return false;
    }

    private static bool UnwrapColRef(ScalarOp expr, ColRefId targetCol, out bool hadCollate)
    {
        hadCollate = false;
        while (expr is ScaCollate coll)
        {
            hadCollate = true;
            expr = coll.Child;
        }

        return expr is ScaColRef c && c.ColRef == targetCol;
    }

    private static bool IsExternalValue(ScalarOp expr, ColRefSet tableCols) =>
        expr is not ScaUnsupported && !expr.UsedColRefs().Overlaps(tableCols);

    private static bool HasDifferentCollation(SqlType left, SqlType right) =>
        left.IsStringFamily
        && right.IsStringFamily
        && left.Collation is not null
        && right.Collation is not null
        && !left.Collation.Equals(right.Collation);

    private static bool IsSeekableLikePattern(ScalarOp pattern, ScalarOp? escape, ColRefSet tableCols, SqlType? columnType)
    {
        if (pattern is ScaConst { Value: string pat })
        {
            if (escape is null)
            {
                return LikePrefixExtraction.Extract(pat, complete: true, escape: null, LikePrefixExtraction.RegularityOf(columnType)) == LikeRangeOutcome.Range;
            }

            if (escape is ScaConst { Value: string esc })
            {
                return esc.Length >= 1
                    && LikePrefixExtraction.Extract(pat, complete: true, escape: esc[0], LikePrefixExtraction.RegularityOf(columnType)) == LikeRangeOutcome.Range;
            }

            return IsExternalValue(escape, tableCols);
        }

        return IsExternalValue(pattern, tableCols) && (escape is null || IsExternalValue(escape, tableCols));
    }

    private static List<ScalarOp> FlattenConjuncts(ScalarOp pred)
    {
        var list = new List<ScalarOp>();
        ScalarOp.CollectConjuncts(pred, list);
        return list;
    }

    private static ScalarOp? CombineConjuncts(List<ScalarOp> list) => list.Count switch
    {
        0 => null,
        1 => list[0],
        _ => new ScaLogical(LogicalBoolOp.And, EquatableList.From(list)),
    };

    public static bool TryBuildSeekRuleContext(
        EngineGroupExpr expr,
        EngineRuleContext context,
        out SeekRuleContext seekCtx)
    {
        var sel = (RelSelect)expr.Op;
        var childGroup = context.Memo.GetGroup(expr.ChildGroupIds[0]);
        var getExpr = childGroup.Expressions.FirstOrDefault(e => e.Op is RelGet);
        var parallel = context.RequiredProperties.Parallel && context.CostContext.EffectiveDop > 1;
        var ctx = parallel ? context.CostContext : context.CostContext with { EffectiveDop = 1 };
        if (getExpr?.Op is not RelGet get || get.TableHints?.ForceScan == true)
        {
            seekCtx = default;
            return false;
        }

        var totalRows = Math.Max(1.0, context.Group.BaseRows);
        var tablePages = EstimateTablePages(get.Table, totalRows);
        seekCtx = new SeekRuleContext(sel, get, ctx, totalRows, tablePages, parallel);
        return true;
    }

    public static DeliveredPlan? TryBuildIndexSeekDeliveredPlan(
        CatalogIndex index,
        in SeekRuleContext seekCtx,
        IReadOnlyList<ColRefId> requiredCols,
        EngineRuleContext context)
    {
        var (seekPred, residualPred, eqBound) = SplitSargablePredicate(
            index,
            seekCtx.Select.Predicate,
            seekCtx.Get.ColumnBindings,
            context.Memo.ColRefs,
            context.CeOptions.EffectiveCompatibilityLevel);
        if (seekPred is null || !SeeksListedColumns(index, seekPred, seekCtx.Get))
        {
            return null;
        }

        var table = seekCtx.Get.Table;
        var seekSel = EngineCardinalityBridge.EstimateSelectivity(table, seekPred, context.Memo.ColRefs, context.CeOptions);
        var seekRows = CardinalityConstants.ApplyRowFloor(seekCtx.TotalRows * seekSel, context.CeOptions.DisableOneRowFloor);
        var order = GetIndexOrder(index, seekCtx.Get.ColumnBindings);
        var planNode = BuildIndexSeekPlan(
            table,
            index,
            requiredCols,
            new SeekPredicates(seekPred, residualPred),
            new SeekEstimates(seekCtx.TotalRows, seekRows, context.Group.EstimatedRows, context.Group.AverageRowBytes, seekCtx.TablePages),
            new SeekPlanContext(seekCtx.Parallel, seekCtx.CostContext, context.Memo.ColRefs));

        return new DeliveredPlan(planNode, order, eqBound, seekCtx.Parallel, IsBatchMode: false);
    }

    private static bool SeeksListedColumns(CatalogIndex index, ScalarOp seekPredicate, RelGet get)
    {
        var listed = get.TableHints?.SeekColumnCount ?? 0;
        var used = seekPredicate.UsedColRefs();
        return index.KeyColumns.Take(listed).All(key => get.ColumnBindings.Any(binding =>
            string.Equals(binding.ColumnName, key, StringComparison.OrdinalIgnoreCase) && used.Contains(binding.ColRef)));
    }

    internal readonly record struct SeekRuleContext(
        RelSelect Select,
        RelGet Get,
        CostModelContext CostContext,
        double TotalRows,
        double TablePages,
        bool Parallel);
}

public abstract class SelectExplorationRuleBase : IEngineRule
{
    public int RuleId { get; set; }

    public abstract string Name { get; }

    public EngineRuleKind Kind => EngineRuleKind.Exploration;

    public EngineStages Stages => EngineStages.AllSearch;

    public abstract int Promise(EngineGroupExpr expr, EngineRuleContext context);

    public bool Matches(EngineGroupExpr expr, EngineRuleContext context)
    {
        if (expr.Op is not RelSelect sel || expr.ChildGroupIds.Count != 1)
        {
            return false;
        }

        var childGroup = context.Memo.GetGroup(expr.ChildGroupIds[0]);
        var used = sel.Predicate.UsedColRefs();
        return !used.IsEmpty && childGroup.Expressions.Any(e => MatchesChildExpression(e, used));
    }

    protected abstract bool MatchesChildExpression(EngineGroupExpr childExpr, ColRefSet used);

    public abstract IEnumerable<EngineSubstitute> Apply(EngineGroupExpr expr, EngineRuleContext context);
}
