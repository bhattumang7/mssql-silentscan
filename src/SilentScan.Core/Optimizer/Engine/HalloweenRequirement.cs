using SilentScan.Core.Catalog;
using SilentScan.Core.Optimizer.Algebrizer;
using SilentScan.Core.Optimizer.Cardinality;
using SilentScan.Core.Optimizer.Cascades;
using SilentScan.Core.Optimizer.Ir;
using SilentScan.Core.TypeInference;

namespace SilentScan.Core.Optimizer.Engine;

public enum HalloweenOutcome
{
    EagerSpool,
    BlockingOperator,
    NoProtectionNeeded,
}

public sealed record HalloweenDecision(HalloweenRequirement? Requirement, string? Decline)
{
    public OptimizationResult Annotate(OptimizationResult result, PhysicalPlanNode? plan)
    {
        ArgumentNullException.ThrowIfNull(result);
        if (Requirement is null)
        {
            return result with { HalloweenDecline = Decline };
        }

        if (plan is null)
        {
            return result with { HalloweenDecline = result.UnmodeledReason };
        }

        var (outcome, reason) = Requirement.Outcome(plan);
        return result with { Halloween = outcome, HalloweenDecline = reason };
    }
}

public sealed record LoopInnerInput(
    IReadOnlyList<CatalogTable> InnerTables,
    IReadOnlyList<CatalogTable> OuterTables,
    bool OuterRowsOverOne,
    bool IsApply,
    bool OuterReferencesDistinct,
    bool IsAntiSemi,
    bool HasResidual);

public sealed record HalloweenRequirement(HalloweenProtection Required, string TargetName, StringComparer Comparer)
{
    private const uint CurrentDatabaseId = 1;

    private const int TargetObjectId = 1;

    private const int OtherObjectId = 2;

    private readonly Dictionary<(bool WillRewind, bool Impossible), HalloweenRequirement> variants = [];

    private bool SplitsBaseIndex { get; init; }

    private DmlMergeActions? OtherSourceMerge { get; init; }

    private bool IsDeletingMerge { get; init; }

    public bool OneRowTopMayProvide(long? maximumRows) =>
        maximumRows == 1
        && !Required.WillBeRewound
        && (Required.State & (HalloweenState.Option04 | HalloweenState.ImaginaryTable | HalloweenState.Option10)) == 0
        && !Required.NeedsPrefetchAnyTable;

    public static HalloweenDecision ForRoot(RelOp root, DmlTarget? target, StringComparer comparer, bool traceFlag8692)
    {
        ArgumentNullException.ThrowIfNull(root);
        ArgumentNullException.ThrowIfNull(comparer);
        if (target is null)
        {
            return new HalloweenDecision(null, null);
        }

        if ((target.UnsupportedShape ?? NotOrdinary(target.Table)) is { } targetReason)
        {
            return new HalloweenDecision(null, targetReason);
        }

        var tables = new List<CatalogTable>();
        if (!CollectReads(root, tables))
        {
            return new HalloweenDecision(null, "the input has a shape whose reads are not ported");
        }

        if (tables.Count != target.Reads)
        {
            return new HalloweenDecision(null, "not every table read of the statement is a read in the plan tree");
        }

        if (tables.Select(NotOrdinary).FirstOrDefault(static reason => reason is not null) is { } readReason)
        {
            return new HalloweenDecision(null, readReason);
        }

        var reads = tables.ConvertAll(table =>
            (CurrentDatabaseId, comparer.Equals(table.QualifiedName, target.Table.QualifiedName) ? TargetObjectId : OtherObjectId));
        var selfReadingMerge = target.Statement == HalloweenStatementType.Merge && reads.Count(static read => read.Item2 == TargetObjectId) >= 2;
        var deletingMerge = target.Statement == HalloweenStatementType.Merge
            && !selfReadingMerge
            && target.MergeActions is { HasDelete: true, HasInsert: false }
            && target.Writes.Count == 0;
        var merge = target.Statement == HalloweenStatementType.Merge && !selfReadingMerge && !deletingMerge ? target.MergeActions : null;
        var statement = merge is not null ? HalloweenStatementType.Update : deletingMerge ? HalloweenStatementType.Delete : target.Statement;
        if (merge is not null && MergeDecline(target, merge, comparer) is { } mergeReason)
        {
            return new HalloweenDecision(null, mergeReason);
        }

        var splitsBaseIndex = ChangesBaseIndexKey(target, comparer);
        var writes = target.Writes.Select(static write => (write.ColumnId, (object)write.NewValue)).ToList();
        var mergeInfo = merge is null
            ? null
            : new HalloweenMergeInfo([.. writes.Select(static write => write.ColumnId)], merge.InsertLocatorColumnIds, merge.HasInsert);
        if (merge is { HasInsert: true })
        {
            writes.AddRange(merge.InsertedColumnIds.Select(static column => (column, (object)ConstraintDomain.Unconstrained)));
        }

        var required = HalloweenDataModification.RequiredOfInput(
            statement,
            new HalloweenTarget(CurrentDatabaseId, TargetObjectId, target.Table.IsMemoryOptimized),
            reads,
            traceFlag8692,
            writes,
            mergeInfo);
        return new HalloweenDecision(
            new HalloweenRequirement(required, target.Table.QualifiedName, comparer)
            {
                SplitsBaseIndex = splitsBaseIndex,
                OtherSourceMerge = merge,
                IsDeletingMerge = deletingMerge,
            },
            null);
    }

    private static string? MergeDecline(DmlTarget target, DmlMergeActions merge, StringComparer comparer)
    {
        if (merge.HasDelete)
        {
            return "a MERGE with a delete action is not ported";
        }

        return target.Writes.Any(write => target.Table.Indexes.Any(index => index.IsUnique
            && index.KeyColumns.Any(key => comparer.Equals(key, target.Table.Columns[(int)write.ColumnId - 1].Name))))
            ? "a MERGE that updates a unique key is not ported"
            : null;
    }

    private static bool ChangesBaseIndexKey(DmlTarget target, StringComparer comparer) =>
        target.Table.Indexes.FirstOrDefault(static index => index.IsClustered) is { IsUnique: true } clustered
        && (MovesPartitionedRow(target, comparer)
            || target.Writes.Any(write => !write.IsConstant
                && clustered.KeyColumns.Any(key => comparer.Equals(key, target.Table.Columns[(int)write.ColumnId - 1].Name))));

    private static bool MovesPartitionedRow(DmlTarget target, StringComparer comparer) =>
        target.Table.PartitioningColumnName is { } partitioning
        && target.Writes.Any(write => comparer.Equals(target.Table.Columns[(int)write.ColumnId - 1].Name, partitioning));

    public HalloweenRequirement? ForInput(PhysicalOperatorKind parent, bool returnsOneRow)
    {
        if ((Required.State & HalloweenState.Impossible) != 0)
        {
            return this;
        }

        return parent switch
        {
            PhysicalOperatorKind.Sort => null,
            PhysicalOperatorKind.HashAggregate => Required.WillBeRewound ? this : null,
            PhysicalOperatorKind.Top => returnsOneRow
                && !Required.WillBeRewound
                && !Required.NeedsPrefetchAnyTable
                && (Required.State & (HalloweenState.Option10 | HalloweenState.ImaginaryTable)) == 0
                    ? null
                    : this,
            _ => this,
        };
    }

    public HalloweenRequirement? ForJoinInput(IReadOnlyList<CatalogTable> inputTables) => ReadsTarget(inputTables) ? this : null;

    public HalloweenRequirement? ForHashBuildInput(IReadOnlyList<CatalogTable> buildTables, bool correlated) =>
        correlated || Required.WillBeRewound || (Required.State & HalloweenState.Impossible) != 0
            ? ForJoinInput(buildTables)
            : null;

    public HalloweenRequirement? ForLoopInnerInput(LoopInnerInput input)
    {
        ArgumentNullException.ThrowIfNull(input);
        var reads = ReadsTarget(input.InnerTables);
        var testsBothSides = input.IsApply && (input.IsAntiSemi || input.HasResidual);
        if (!reads && !input.IsAntiSemi && !testsBothSides)
        {
            return null;
        }

        var willRewind = input.OuterRowsOverOne && !(input.IsApply && input.OuterReferencesDistinct);
        var impossible = input.IsApply
            ? testsBothSides && input.InnerTables.Any(inner => input.OuterTables.Any(outer => Comparer.Equals(inner.QualifiedName, outer.QualifiedName)))
            : input.IsAntiSemi;
        return Variant(willRewind, impossible);
    }

    private HalloweenRequirement Variant(bool willRewind, bool impossible)
    {
        if (!willRewind && !impossible)
        {
            return this;
        }

        if (!variants.TryGetValue((willRewind, impossible), out var variant))
        {
            var protection = new HalloweenProtection();
            protection.Copy(Required);
            protection.State = Required.State;
            if (willRewind)
            {
                protection.SetWillRewindAllTables();
            }

            if (impossible)
            {
                protection.SetImpossible(HalloweenStatementType.Delete);
            }

            variant = new HalloweenRequirement(protection, TargetName, Comparer);
            variants.Add((willRewind, impossible), variant);
        }

        return variant;
    }

    private bool ReadsTarget(IReadOnlyList<CatalogTable> tables) =>
        tables.Any(table => Comparer.Equals(table.QualifiedName, TargetName));

    private bool ReadsTarget(PhysicalPlanNode node) =>
        (node.Metadata?.Table is { } table && Comparer.Equals(table.QualifiedName, TargetName)) || node.Children.Any(ReadsTarget);

    public bool Satisfies(PhysicalPlanNode plan) => Derive(plan) is { } delivered && delivered.SatisfiesRequired(Required);

    public HalloweenProtection? Derive(PhysicalPlanNode node)
    {
        ArgumentNullException.ThrowIfNull(node);
        return node.Kind switch
        {
            PhysicalOperatorKind.TableScan
                or PhysicalOperatorKind.ClusteredIndexScan
                or PhysicalOperatorKind.ClusteredIndexSeek
                or PhysicalOperatorKind.IndexScan
                or PhysicalOperatorKind.IndexSeek
                or PhysicalOperatorKind.KeyLookup => Read(node),
            PhysicalOperatorKind.NestedLoopsJoin when node.Children.Count == 2 => LoopJoin(node),
            PhysicalOperatorKind.HashJoin when node.Children.Count == 2 && node.Details.AdaptiveThresholdRows is null => HashJoin(node),
            PhysicalOperatorKind.MergeJoin when node.Children.Count == 2 => Join(node, rewindsInner: false),
            PhysicalOperatorKind.HashUnion => UnionInputs(node, buildBlocks: !node.Details.IsCorrelatedJoin && (Required.State & HalloweenState.Impossible) == 0),
            PhysicalOperatorKind.MergeUnion => UnionInputs(node, buildBlocks: false),
            PhysicalOperatorKind.Filter
                or PhysicalOperatorKind.StreamAggregate
                or PhysicalOperatorKind.WindowAggregate
                or PhysicalOperatorKind.ParallelExchange when node.Children.Count == 1 => Derive(node.Children[0]),
            PhysicalOperatorKind.Sort or PhysicalOperatorKind.HashAggregate when node.Children.Count == 1 => Blocking(node.Children[0]),
            PhysicalOperatorKind.TableSpool when node.Metadata is { IsHalloweenSpool: true } => new HalloweenProtection { State = HalloweenState.Satisfied },
            PhysicalOperatorKind.Top when node.Children.Count == 1 => ReturnsOneRow(node) ? Blocking(node.Children[0]) : Derive(node.Children[0]),
            _ => null,
        };
    }

    public (HalloweenOutcome? Outcome, string? Decline) Outcome(PhysicalPlanNode plan)
    {
        ArgumentNullException.ThrowIfNull(plan);
        if (OtherSourceMerge is not null && ReadsTargetThroughAnotherIndex(plan))
        {
            return (null, "the columns a MERGE reads from its target are not in the plan tree, so the index it reads is not known");
        }

        if (IsDeletingMerge && HasEagerSpool(plan))
        {
            return (null, "where a MERGE that only deletes is turned into a DELETE is not identified, and the two ask for different protection on a rewound read");
        }

        if (SplitsBaseIndex && plan.EstimatedRows > 1.0)
        {
            return (Required.HasAny ? HalloweenOutcome.BlockingOperator : HalloweenOutcome.NoProtectionNeeded, null);
        }

        if (HasEagerSpool(plan))
        {
            return (HalloweenOutcome.EagerSpool, null);
        }

        if (Derive(plan) is not { } delivered)
        {
            return (null, $"the protection delivered by the {plan.Kind} plan is not ported");
        }

        if (!delivered.SatisfiesRequired(Required))
        {
            return (null, "the plan lacks the protection and no eager spool could be costed");
        }

        return (OtherSourceMerge is null && Required.HasAny && HasBlockingOperator(plan) ? HalloweenOutcome.BlockingOperator : HalloweenOutcome.NoProtectionNeeded, null);
    }

    private bool ReadsTargetThroughAnotherIndex(PhysicalPlanNode node) =>
        (node.Kind is PhysicalOperatorKind.IndexScan or PhysicalOperatorKind.IndexSeek
            && node.Metadata?.Table is { } table
            && Comparer.Equals(table.QualifiedName, TargetName))
        || node.Children.Any(ReadsTargetThroughAnotherIndex);

    private static bool HasEagerSpool(PhysicalPlanNode node) =>
        node.Metadata is { IsHalloweenSpool: true } || node.Children.Any(HasEagerSpool);

    private bool HasBlockingOperator(PhysicalPlanNode node) =>
        (node.Kind == PhysicalOperatorKind.HashJoin && node.Children.Count == 2 && ReadsTarget(node.Children[0]))
        || (node.Kind == PhysicalOperatorKind.HashUnion && ReadsTarget(node.Children[0]))
        || node.Kind is PhysicalOperatorKind.Sort or PhysicalOperatorKind.HashAggregate
        || (node.Kind == PhysicalOperatorKind.Top && ReturnsOneRow(node))
        || node.Children.Any(HasBlockingOperator);

    private static bool ReturnsOneRow(PhysicalPlanNode node) =>
        node.EstimatedRows <= 1.0 && node.Metadata is { TopN: <= 1, IsPercentTop: false, IsVariableTop: false };

    private HalloweenProtection? Read(PhysicalPlanNode node)
    {
        if (node.Metadata?.Table is not { } table)
        {
            return null;
        }

        var clustered = table.Indexes.FirstOrDefault(static index => index.IsClustered);
        var index = node.Kind switch
        {
            PhysicalOperatorKind.ClusteredIndexScan or PhysicalOperatorKind.ClusteredIndexSeek or PhysicalOperatorKind.KeyLookup =>
                node.Metadata.Index ?? clustered,
            PhysicalOperatorKind.TableScan => null,
            _ => node.Metadata.Index,
        };
        if (index is null && node.Kind is PhysicalOperatorKind.IndexScan or PhysicalOperatorKind.IndexSeek)
        {
            return null;
        }

        var keys = new List<string>(index?.KeyColumns ?? []);
        if (index is { IsClustered: false, IsUnique: false } && clustered is not null)
        {
            keys.AddRange(clustered.KeyColumns.Where(key => !keys.Contains(key, Comparer)));
        }

        var constraints = new Dictionary<uint, ConstraintDomain>();
        Constrain(table, node.Metadata.SeekPredicate, constraints);
        Constrain(table, node.Metadata.ResidualPredicate, constraints);
        Constrain(table, node.Metadata.Predicate, constraints);
        var delivered = new HalloweenProtection();
        delivered.UseTable(
            CurrentDatabaseId,
            Comparer.Equals(table.QualifiedName, TargetName) ? TargetObjectId : OtherObjectId,
            table: null,
            [.. keys.Select(key => ColumnId(table, key)).Where(static id => id != 0)],
            constraints);
        foreach (var child in node.Children)
        {
            if (Derive(child) is not { } below)
            {
                return null;
            }

            delivered.AddTables(below, HalloweenStatementType.Select);
        }

        return delivered;
    }

    private HalloweenProtection? LoopJoin(PhysicalPlanNode node)
    {
        if (node.Details.RewindsInner is { } rewinds)
        {
            return Join(node, rewinds);
        }

        return node.Children[1].Kind == PhysicalOperatorKind.KeyLookup ? Join(node, rewindsInner: false) : null;
    }

    private HalloweenProtection? Join(PhysicalPlanNode node, bool rewindsInner)
    {
        if (Derive(node.Children[0]) is not { } outer || Derive(node.Children[1]) is not { } inner)
        {
            return null;
        }

        if (rewindsInner)
        {
            inner.SetRewoundBelowAllTables();
        }

        if (node.Details.OuterReferencesDistinct
            && node.Children[1].Kind is PhysicalOperatorKind.ClusteredIndexSeek or PhysicalOperatorKind.IndexSeek)
        {
            inner.SetComparisonKeysDistinctAllTables();
        }

        return Union(outer, inner);
    }

    private HalloweenProtection? HashJoin(PhysicalPlanNode node)
    {
        if (node.Details.IsCorrelatedJoin || (Required.State & HalloweenState.Impossible) != 0)
        {
            return Join(node, rewindsInner: false);
        }

        return Blocking(node.Children[0]) is { } build && Derive(node.Children[1]) is { } probe
            ? Union(build, probe)
            : null;
    }

    private HalloweenProtection? UnionInputs(PhysicalPlanNode node, bool buildBlocks)
    {
        var delivered = buildBlocks ? Blocking(node.Children[0]) : Derive(node.Children[0]);
        for (var i = 1; i < node.Children.Count && delivered is not null; i++)
        {
            delivered = Derive(node.Children[i]) is { } next ? Union(delivered, next) : null;
        }

        return delivered;
    }

    private static HalloweenProtection Union(HalloweenProtection first, HalloweenProtection second)
    {
        first.State &= ~HalloweenState.RequiredForm;
        first.AddTables(second, HalloweenStatementType.Select);
        first.State |= second.State & HalloweenState.Option10;
        return first;
    }

    private HalloweenProtection? Blocking(PhysicalPlanNode input)
    {
        if (Derive(input) is not { } below)
        {
            return null;
        }

        var delivered = new HalloweenProtection();
        delivered.State &= ~HalloweenState.RequiredForm;
        delivered.Copy(below);
        delivered.SetProtectedIfNotRewoundAllTables();
        if (!Required.WillBeRewound)
        {
            delivered.ClearRewoundBelowAllTables();
        }

        delivered.ClearNonPrefetchableRequired();
        return delivered;
    }

    private uint ColumnId(CatalogTable table, string name)
    {
        for (var ordinal = 0; ordinal < table.Columns.Count; ordinal++)
        {
            if (Comparer.Equals(table.Columns[ordinal].Name, name))
            {
                return (uint)(ordinal + 1);
            }
        }

        return 0;
    }

    private void Constrain(CatalogTable table, IFilterPredicate? predicate, Dictionary<uint, ConstraintDomain> constraints)
    {
        (string Column, ConstraintDomain Domain)? found = predicate switch
        {
            ColumnComparisonPredicate { IsUnknownVariable: false } compare =>
                (compare.ColumnName, ConstraintDomain.FromComparison(compare.Operator, compare.ConstantValue, compare.IsDistinctFrom)),
            ColumnBetweenPredicate { IsUnknownVariable: false, LowInclusive: true, HighInclusive: true } between =>
                (between.ColumnName, ConstraintDomain.FromBetween(between.LowValue, between.HighValue, isNot: false)),
            ColumnInListPredicate { HasUnknownVariables: false } list => (list.ColumnName, ConstraintDomain.FromInList(list.Values, list.IsNot)),
            ColumnNullPredicate isNull => (isNull.ColumnName, isNull.IsNotNull ? ConstraintDomain.NotNull : ConstraintDomain.NullOnly),
            _ => null,
        };
        if (predicate is AndFilterPredicate and)
        {
            foreach (var child in and.Children)
            {
                Constrain(table, child, constraints);
            }
        }

        if (found is not { } constraint)
        {
            return;
        }

        var id = ColumnId(table, constraint.Column);
        if (id == 0)
        {
            return;
        }

        constraints[id] = constraints.TryGetValue(id, out var existing) ? existing.Intersect(constraint.Domain) : constraint.Domain;
    }

    private static string? NotOrdinary(CatalogTable table)
    {
        if (table.Kind != CatalogTableKind.Table)
        {
            return $"{table.QualifiedName} is not a base table";
        }

        if (table.Columns.Any(column => column.Type is { } type && IsLargeObject(type)))
        {
            return $"{table.QualifiedName} has a large object column";
        }

        if (table.Indexes.Any(index => index.IsColumnstore))
        {
            return $"{table.QualifiedName} has a columnstore index";
        }

        if (table.Indexes.Any(index => index.IsXmlIndex))
        {
            return $"{table.QualifiedName} has an XML index";
        }

        return table.RowCount is null ? $"{table.QualifiedName} has no row count" : null;
    }

    private static bool IsLargeObject(SqlType type) =>
        type.IsMax || type.Category is SqlTypeCategory.Text or SqlTypeCategory.NText or SqlTypeCategory.Image or SqlTypeCategory.Xml;

    private static bool CollectReads(RelOp op, List<CatalogTable> tables)
    {
        switch (op)
        {
            case RelGet { TvfKind: null, Table.Kind: CatalogTableKind.Table } get:
                tables.Add(get.Table);
                return true;
            case RelConstTableGet:
                return true;
            case RelSelect select:
                return CollectReads(select.Child, tables);
            case RelProject project:
                return CollectReads(project.Child, tables);
            case RelTop top:
                return CollectReads(top.Child, tables);
            case RelSort sort:
                return CollectReads(sort.Child, tables);
            case RelGroupBy group:
                return CollectReads(group.Child, tables);
            case RelSequenceProject window:
                return CollectReads(window.Child, tables);
            case RelJoin join:
                return CollectReads(join.Left, tables) && CollectReads(join.Right, tables);
            default:
                return false;
        }
    }
}
