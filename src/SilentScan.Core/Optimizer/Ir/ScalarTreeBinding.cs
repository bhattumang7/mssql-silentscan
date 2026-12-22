namespace SilentScan.Core.Optimizer.Ir;

public sealed class ScalarBindScope
{
    public bool InConditionalExpression { get; set; }

    public object? GroupingScope { get; set; }

    public bool GroupingScopeConflict { get; set; }

    public object? AggregateScope { get; set; }

    public bool AggregateScopeFlag { get; set; }
}

public abstract class ScalarTreeBinding<TExpression>
    where TExpression : class
{
    private const int ConditionalClass = 0x82;

    private const int IntrinsicClass = 0x58;

    private const int AggregateClass = 0x5a;

    private const int GraphColumnClass = 0x87;

    private const int ConstantClass = 0x62;

    private const int IdentifierClass = 0x63;

    private const int ConditionalIntrinsic = 0x24;

    private const int ParameterSequenceIntrinsic = 0x1ad;

    private const byte UntypedCode = 0x1f;

    private const int GraphSequenceKind = 2;

    public bool QueryHasUdtValue { get; private set; }

    protected abstract TExpression PrepareBind(TExpression expression, ScalarBindScope scope);

    protected abstract int ClassOf(TExpression expression);

    protected abstract int IntrinsicOf(TExpression expression);

    protected abstract byte TypeCodeOf(TExpression expression);

    protected abstract IList<TExpression?> ChildrenOf(TExpression expression);

    protected abstract TExpression BindChild(TExpression expression, int index, TExpression child, ScalarBindScope scope);

    protected abstract bool ChildNeedsXmlFinalize(TExpression expression, int index, TExpression child);

    protected abstract TExpression FinalizeXml(TExpression child, ScalarBindScope scope);

    protected abstract object? SimpleColumnOf(TExpression child);

    protected abstract int SequenceKindOf(object column);

    protected abstract TExpression GraphInternalColumn(object column);

    protected abstract void MarkSequenceColumn(object column, bool parameterSequence);

    protected abstract void BindSelf(TExpression expression, ScalarBindScope scope);

    protected abstract bool HasErrors();

    protected abstract void DeriveType(TExpression expression, ScalarBindScope scope, bool raise);

    protected abstract TExpression CompleteBind(TExpression expression, ScalarBindScope scope);

    protected abstract TExpression NullExpression();

    protected abstract TExpression? LookupGroupingColumn(object groupingScope, TExpression expression);

    protected abstract bool InTypeDeduction();

    protected abstract TExpression Fold(TExpression expression);

    protected abstract void PostBind(TExpression expression, ScalarBindScope scope);

    public TExpression Bind(TExpression expression, ScalarBindScope scope)
    {
        ArgumentNullException.ThrowIfNull(expression);
        ArgumentNullException.ThrowIfNull(scope);
        var bound = PrepareBind(expression, scope);
        var node = bound;
        var previouslyConditional = scope.InConditionalExpression;
        var nodeClass = ClassOf(node);
        if (nodeClass == ConditionalClass || (nodeClass == IntrinsicClass && IntrinsicOf(node) == ConditionalIntrinsic))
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

    private TExpression BindPrepared(TExpression bound, TExpression node, ScalarBindScope scope)
    {
        if (ClassOf(node) == AggregateClass)
        {
            scope.AggregateScope = null;
            scope.AggregateScopeFlag = false;
        }

        object? grouping = null;
        var conflict = false;
        var children = ChildrenOf(bound);
        for (var index = 0; index < children.Count; index++)
        {
            BindOneChild(bound, node, children, index, scope, ref grouping, ref conflict);
        }

        scope.GroupingScope = null;
        scope.GroupingScopeConflict = false;
        BindSelf(node, scope);
        if (ChildrenOf(bound).Count == 0)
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
            if (TypeCodeOf(node) == UntypedCode && ClassOf(node) is not (ConstantClass or IdentifierClass))
            {
                return NullExpression();
            }

            if (TypeCodeOf(node) == TdsTypeCode.UserDefined)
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
        TExpression bound,
        TExpression node,
        IList<TExpression?> children,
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
        if (ClassOf(node) == GraphColumnClass && column is not null && SequenceKindOf(column) == GraphSequenceKind)
        {
            children[index] = GraphInternalColumn(column);
        }
        else
        {
            children[index] = result;
        }

        if (column is not null)
        {
            var parameterSequence = ClassOf(bound) == IntrinsicClass && IntrinsicOf(bound) == ParameterSequenceIntrinsic;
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
