using SilentScan.Core.Catalog;
using SilentScan.Core.Optimizer.Algebrizer;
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

public sealed record HalloweenRequirement(HalloweenProtection Required, string TargetName, StringComparer Comparer)
{
    private const uint CurrentDatabaseId = 1;

    private const int TargetObjectId = 1;

    private const int OtherObjectId = 2;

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

        if (SingleTableBelow(root) is not { } read)
        {
            return new HalloweenDecision(null, "the input is not a single base table: joins and other shapes are not ported");
        }

        if (NotOrdinary(read) is { } readReason)
        {
            return new HalloweenDecision(null, readReason);
        }

        var readObjectId = comparer.Equals(read.QualifiedName, target.Table.QualifiedName) ? TargetObjectId : OtherObjectId;
        var required = HalloweenDataModification.RequiredOfInput(
            target.Statement,
            new HalloweenTarget(CurrentDatabaseId, TargetObjectId, target.Table.IsMemoryOptimized),
            [(CurrentDatabaseId, readObjectId)],
            traceFlag8692);
        return new HalloweenDecision(new HalloweenRequirement(required, target.Table.QualifiedName, comparer), null);
    }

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
            PhysicalOperatorKind.NestedLoopsJoin when node.Children is [_, { Kind: PhysicalOperatorKind.KeyLookup }] => Combined(node),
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

        return (Required.HasAny && HasBlockingOperator(plan) ? HalloweenOutcome.BlockingOperator : HalloweenOutcome.NoProtectionNeeded, null);
    }

    private static bool HasEagerSpool(PhysicalPlanNode node) =>
        node.Metadata is { IsHalloweenSpool: true } || node.Children.Any(HasEagerSpool);

    private static bool HasBlockingOperator(PhysicalPlanNode node) =>
        node.Kind is PhysicalOperatorKind.Sort or PhysicalOperatorKind.HashAggregate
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

        var delivered = new HalloweenProtection();
        delivered.UseTable(CurrentDatabaseId, Comparer.Equals(table.QualifiedName, TargetName) ? TargetObjectId : OtherObjectId, table: null);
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

    private HalloweenProtection? Combined(PhysicalPlanNode node)
    {
        if (Derive(node.Children[0]) is not { } outer || Derive(node.Children[1]) is not { } inner)
        {
            return null;
        }

        outer.AddTables(inner, HalloweenStatementType.Select);
        return outer;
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

    private static CatalogTable? SingleTableBelow(RelOp op) => op switch
    {
        RelGet { TvfKind: null, Table.Kind: CatalogTableKind.Table } get => get.Table,
        RelSelect select => SingleTableBelow(select.Child),
        RelProject project => SingleTableBelow(project.Child),
        RelTop top => SingleTableBelow(top.Child),
        RelSort sort => SingleTableBelow(sort.Child),
        RelGroupBy group => SingleTableBelow(group.Child),
        RelSequenceProject window => SingleTableBelow(window.Child),
        _ => null,
    };
}
