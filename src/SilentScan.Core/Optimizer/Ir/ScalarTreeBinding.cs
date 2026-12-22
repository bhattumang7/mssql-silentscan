namespace SilentScan.Core.Optimizer.Ir;

public sealed class ScalarBindScope
{
    public bool InConditionalExpression { get; set; }

    public object? GroupingScope { get; set; }

    public bool GroupingScopeConflict { get; set; }

    public object? AggregateScope { get; set; }

    public bool AggregateScopeFlag { get; set; }
}

public abstract class ScalarTreeBinding
{
    private const int ConditionalIntrinsic = 0x24;

    private const int ParameterSequenceIntrinsic = 0x1ad;

    private const byte UntypedCode = 0x1f;

    private const int GraphSequenceKind = 2;

    public bool QueryHasUdtValue { get; private set; }

    protected abstract BoundExpression PrepareBind(BoundExpression expression, ScalarBindScope scope);

    protected abstract BoundExpression BindChild(BoundExpression expression, int index, BoundExpression child, ScalarBindScope scope);

    protected abstract bool ChildNeedsXmlFinalize(BoundExpression expression, int index, BoundExpression child);

    protected abstract BoundExpression FinalizeXml(BoundExpression child, ScalarBindScope scope);

    protected abstract object? SimpleColumnOf(BoundExpression child);

    protected abstract int SequenceKindOf(object column);

    protected abstract BoundExpression GraphInternalColumn(object column);

    protected abstract void MarkSequenceColumn(object column, bool parameterSequence);

    protected abstract void BindSelf(BoundExpression expression, ScalarBindScope scope);

    protected abstract bool HasErrors();

    protected abstract void DeriveType(BoundExpression expression, ScalarBindScope scope, bool raise);

    protected abstract BoundExpression CompleteBind(BoundExpression expression, ScalarBindScope scope);

    protected abstract BoundExpression NullExpression();

    protected abstract BoundExpression? LookupGroupingColumn(object groupingScope, BoundExpression expression);

    protected abstract bool InTypeDeduction();

    protected abstract BoundExpression Fold(BoundExpression expression);

    protected abstract void PostBind(BoundExpression expression, ScalarBindScope scope);

    public BoundExpression Bind(BoundExpression expression, ScalarBindScope scope)
    {
        ArgumentNullException.ThrowIfNull(expression);
        ArgumentNullException.ThrowIfNull(scope);
        var bound = PrepareBind(expression, scope);
        var node = bound;
        var previouslyConditional = scope.InConditionalExpression;
        var nodeClass = node.Operator.ClassNo;
        if (nodeClass == ScalarClassNo.Case || (nodeClass == ScalarClassNo.Intrinsic && node.Operator.IntrinsicId == ConditionalIntrinsic))
        {
            scope.InConditionalExpression = true;
        }

        try
        {
            return BindPrepared(bound, node, scope);
        }
        finally
        {
            scope.InConditionalExpression = previouslyConditional;
        }
    }

    private BoundExpression BindPrepared(BoundExpression bound, BoundExpression node, ScalarBindScope scope)
    {
        if (node.Operator.ClassNo == ScalarClassNo.Aggregate)
        {
            scope.AggregateScope = null;
            scope.AggregateScopeFlag = false;
        }

        object? grouping = null;
        var conflict = false;
        var children = bound.Children;
        for (var index = 0; index < children.Length; index++)
        {
            BindOneChild(bound, node, children, index, scope, ref grouping, ref conflict);
        }

        scope.GroupingScope = null;
        scope.GroupingScopeConflict = false;
        BindSelf(node, scope);
        if (bound.Children.Length == 0)
        {
            grouping = scope.GroupingScope;
            conflict = scope.GroupingScopeConflict;
        }
        else
        {
            scope.GroupingScope = grouping;
            scope.GroupingScopeConflict = conflict;
        }

        if (!HasErrors())
        {
            DeriveType(bound, scope, true);
        }

        if (!HasErrors())
        {
            bound = CompleteBind(node, scope);
            node = bound;
            conflict |= scope.GroupingScopeConflict;
            if (!conflict && scope.GroupingScope is { } found)
            {
                if (grouping is null)
                {
                    grouping = found;
                }
                else
                {
                    conflict = !ReferenceEquals(found, grouping);
                }
            }
        }

        if (!HasErrors())
        {
            if (node.Operator.Type.Xvt == UntypedCode && node.Operator.ClassNo is not (ScalarClassNo.Constant or ScalarClassNo.Identifier))
            {
                return NullExpression();
            }

            if (node.Operator.Type.Xvt == TdsTypeCode.UserDefined)
            {
                QueryHasUdtValue = true;
            }

            if (grouping is not null && !conflict && LookupGroupingColumn(grouping, bound) is { } reference)
            {
                bound = reference;
                node = reference;
                grouping = null;
            }
        }

        if (!HasErrors() && !InTypeDeduction())
        {
            bound = Fold(bound);
            node = bound;
        }

        scope.GroupingScope = grouping;
        scope.GroupingScopeConflict = conflict;
        PostBind(node, scope);
        return bound;
    }

    private void BindOneChild(
        BoundExpression bound,
        BoundExpression node,
        BoundExpression?[] children,
        int index,
        ScalarBindScope scope,
        ref object? grouping,
        ref bool conflict)
    {
        if (children[index] is not { } child)
        {
            return;
        }

        var result = BindChild(node, index, child, scope);
        if (ChildNeedsXmlFinalize(node, index, result))
        {
            result = FinalizeXml(result, scope);
        }

        var column = SimpleColumnOf(result);
        if (node.Operator.ClassNo == ScalarClassNo.GraphColumn && column is not null && SequenceKindOf(column) == GraphSequenceKind)
        {
            children[index] = GraphInternalColumn(column);
        }
        else
        {
            children[index] = result;
        }

        if (column is not null)
        {
            var parameterSequence = bound.Operator.ClassNo == ScalarClassNo.Intrinsic && bound.Operator.IntrinsicId == ParameterSequenceIntrinsic;
            MarkSequenceColumn(column, parameterSequence);
        }

        conflict |= scope.GroupingScopeConflict;
        if (conflict || scope.GroupingScope is not { } found)
        {
            return;
        }

        if (grouping is null)
        {
            grouping = found;
        }
        else
        {
            conflict = !ReferenceEquals(found, grouping);
        }
    }
}
