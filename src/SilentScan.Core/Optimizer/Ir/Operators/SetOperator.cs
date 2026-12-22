namespace SilentScan.Core.Optimizer.Ir.Operators;

public enum BoundSetKind
{
    Union,
    UnionAll,
    Intersect,
    Except,
}

public sealed class SetOperator(object arena, BoundSetKind kind, uint lineNumber) : RelationalOperator(arena, lineNumber)
{
    public const int UnequalColumnCounts = 205;

    public const int IntersectionReason = 0x10;

    private const int ErrorSeverity = 16;

    private const int FatalSeverity = 25;

    private const byte AbandonBits = 0x18;

    private const byte NotNullBit = 1;

    public BoundSetKind Kind { get; } = kind;

    public bool SkipsFirstDistinct { get; set; }

    public override int ClassNo => Kind switch
    {
        BoundSetKind.Union => BoundClassCode.Union,
        BoundSetKind.UnionAll => BoundClassCode.UnionAll,
        _ => BoundClassCode.IntersectExcept,
    };

    private bool Intersects => Kind is BoundSetKind.Intersect or BoundSetKind.Except;

    private DominantOperator Dominance => Kind switch
    {
        BoundSetKind.Union => DominantOperator.Union,
        BoundSetKind.UnionAll => DominantOperator.UnionAll,
        BoundSetKind.Intersect => DominantOperator.Intersect,
        _ => DominantOperator.Except,
    };

    protected override void BindNode(BoundExpression node, SelectBinder binder, SelectFrame frame)
    {
        ArgumentNullException.ThrowIfNull(node);
        ArgumentNullException.ThrowIfNull(binder);
        ArgumentNullException.ThrowIfNull(frame);
        var query = binder.QueryState;
        if (query.ViewBlockReason == -1)
        {
            query.ViewBlockReason = IntersectionReason;
        }

        var spaces = new ColumnNameSpace[node.Children.Length];
        for (var index = 0; index < node.Children.Length; index++)
        {
            var child = node.Children[index]!;
            if (child.Operator is SetOperator nested)
            {
                nested.SkipsFirstDistinct = Intersects;
            }

            frame.NameSpace = null;
            binder.BindOperator(child, frame);
            var space = frame.NameSpace;
            if ((frame.Byte55 & AbandonBits) != 0)
            {
                return;
            }

            binder.ValidateNamespace(space);
            spaces[index] = space ?? throw new NotSupportedException("set operation over a missing name space");
        }

        if (!binder.HasErrors)
        {
            BindSelf(node, binder, frame, spaces);
        }
    }

    private void BindSelf(BoundExpression node, SelectBinder binder, SelectFrame frame, ColumnNameSpace[] spaces)
    {
        var count = spaces[0].ColumnCount();
        var columns = new ComputedValueReference[spaces.Length][];
        for (var child = 0; child < spaces.Length; child++)
        {
            if (spaces[child].ColumnCount() != count)
            {
                binder.Report(new EngineError(UnequalColumnCounts, ErrorSeverity, 1));
                binder.Report(new EngineError(UnequalColumnCounts, FatalSeverity, 1));
                throw new EngineErrorException(UnequalColumnCounts);
            }

            columns[child] = ColumnsOf(spaces[child], count);
        }

        var results = DeriveTypes(binder, frame, columns, count);
        if (binder.HasErrors)
        {
            return;
        }

        if (Intersects)
        {
            CastIntersectColumns(node, binder, columns, results);
        }
        else
        {
            CastColumns(node, binder, columns, results);
        }

        if (binder.HasErrors)
        {
            return;
        }

        if (Intersects)
        {
            BindSemiJoin(node, binder, columns);
        }
        else
        {
            frame.NameSpace = UnionSpace(node, binder, columns[0], results);
        }
    }

    private static ComputedValueReference[] ColumnsOf(ColumnNameSpace space, int count)
    {
        var result = new ComputedValueReference[count];
        space.StartColumns();
        for (var index = 0; index < count; index++)
        {
            result[index] = space.NextColumn() as ComputedValueReference
                ?? throw new NotSupportedException("set operation column that is not a computed column");
        }

        return result;
    }

    private static BoundExpression Source(ComputedValueReference column) =>
        column.Element?.Children[0] ?? throw new InvalidOperationException("A column of a set operation has no element.");

    private static byte LabelOf(BoundOperator source) =>
        TypeComparabilityCheck.IsCharacter(source.Type) ? source.Coercibility : (byte)0;

    private AlgTypeInfo[] DeriveTypes(SelectBinder binder, SelectFrame frame, ComputedValueReference[][] columns, int count)
    {
        var results = new AlgTypeInfo[count];
        var setOrdering = binder.UsesSetOrdering(frame);
        for (var index = 0; index < count && !binder.HasErrors; index++)
        {
            var inputs = new AlgTypeInfo[columns.Length];
            var constants = new RuleConstant?[columns.Length];
            for (var child = 0; child < columns.Length; child++)
            {
                var source = Source(columns[child][index]).Operator;
                inputs[child] = new AlgTypeInfo(source.Type, 0, LabelOf(source));
                constants[child] = (source as BoundConstant)?.Value;
            }

            if (binder.DominantTypeOf(inputs, constants, Dominance, setOrdering, out var dominant))
            {
                results[index] = dominant;
            }
        }

        return results;
    }

    private static void CastColumns(BoundExpression node, SelectBinder binder, ComputedValueReference[][] columns, AlgTypeInfo[] results)
    {
        for (var child = 0; child < node.Children.Length; child++)
        {
            var needed = false;
            for (var index = 0; index < results.Length && !needed; index++)
            {
                needed = binder.NeedsConversion(Source(columns[child][index]).Operator.Type, results[index].Type);
            }

            if (!needed)
            {
                continue;
            }

            for (var index = 0; index < results.Length; index++)
            {
                var target = new CastTarget(results[index].Type, 0, results[index].CharacterFlag, 0);
                if (!binder.CastColumn(columns[child][index].Element!, target))
                {
                    return;
                }
            }
        }
    }

    private static void CastIntersectColumns(BoundExpression node, SelectBinder binder, ComputedValueReference[][] columns, AlgTypeInfo[] results)
    {
        for (var child = 0; child < node.Children.Length; child++)
        {
            var overwrite = new bool[results.Length];
            var needed = false;
            for (var index = 0; index < results.Length; index++)
            {
                var own = Source(columns[child][index]).Operator.Type;
                var result = results[index].Type;
                if (binder.NeedsConversion(own, result))
                {
                    needed = true;
                }
                else if (!TypeInfoEquality.IsEqual(result, own, false, false, true) && result.Xvt != 0)
                {
                    overwrite[index] = true;
                    needed = true;
                }
            }

            if (!needed)
            {
                continue;
            }

            for (var index = 0; index < results.Length; index++)
            {
                var source = Source(columns[child][index]).Operator;
                var result = results[index].Type;
                var flags = (byte)((result.Flags & ~NotNullBit) | (source.Type.Flags & NotNullBit));
                var typed = result with { Flags = flags };
                if (overwrite[index])
                {
                    source.SetType(typed);
                    continue;
                }

                var target = new CastTarget(typed, 0, results[index].CharacterFlag, 0);
                if (!binder.CastColumn(columns[child][index].Element!, target))
                {
                    return;
                }
            }
        }
    }

    private UnionNameSpace UnionSpace(BoundExpression node, SelectBinder binder, ComputedValueReference[] first, AlgTypeInfo[] results)
    {
        var listed = new List<ValueReference>();
        var hash = new ColumnHash(binder.ColumnNames);
        for (var index = 0; index < results.Length; index++)
        {
            var value = new ComputedValueReference(first[index].Name, results[index].Type.CollationWord, false) { Names = binder.ColumnNames };
            var holder = new IdentifierOperator(Arena, results[index].Type, node.Operator.LineNumber, first[index])
            {
                Coercibility = results[index].CharacterFlag,
            };
            value.Element = new BoundExpression(new SelectElementOperator(Arena, node.Operator.LineNumber, value), new BoundExpression(holder));
            listed.Add(value);
            hash.Add(value);
        }

        return binder.UnionColumnsSpace(hash, listed);
    }

    private void BindSemiJoin(BoundExpression node, SelectBinder binder, ComputedValueReference[][] columns)
    {
        if (!SkipsFirstDistinct)
        {
            node.Children[0] = binder.GenDistinct(node.Children[0]!, columns[0]);
            if (binder.HasErrors)
            {
                return;
            }
        }

        throw new NotSupportedException("semi-join predicates of INTERSECT and EXCEPT");
    }
}
