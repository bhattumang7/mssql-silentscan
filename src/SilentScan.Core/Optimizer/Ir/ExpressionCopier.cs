namespace SilentScan.Core.Optimizer.Ir;

public interface ICopyEnvironment : IEngineErrorSink, IStackBudget
{
    string ComposeName(IReadOnlyList<string> parts);

    void InitializeRemoteReference(RemoteTableValueReference copy);

    void ApplyRemoteColumnType(RemoteTableValueReference copy, RemoteTableValueReference source);

    void SetDerivedTableName(RemoteTableValueReference copy, string name);

    bool RemoteSourceNeedsExtraStep(RemoteTableValueReference source);

    void ApplyRemoteExtraStep(RemoteTableValueReference copy);
}

public static class ExpressionCopier
{
    public const int StackExhaustedError = 440;

    private const ulong MinimumStackBytes = 0x34e20;

    private const int LocatorClassNo = 0xcc;

    private const int CursorClassNo = 0xce;

    private const int TableClassNo = 0xef;

    private const int RestrictedChildrenClassNo = 0x105;

    private const int RestrictedState = 2;

    private const byte NestedFlag = 1;

    private const byte CarriedFlag = 8;

    private const byte LocatorTableFlag = 0x40;

    private const ushort SessionObjectBit = 0x400;

    private const byte CursorFlag = 8;

    private const int DescriptorSourceKind = 3;

    public static BoundExpression Copy(
        BoundExpression source,
        object arena,
        ValueReferenceMap? map,
        IDictionary<BoundExpression, BoundExpression>? replacements,
        ICopyEnvironment environment)
    {
        if (environment.AvailableStackBytes < MinimumStackBytes)
        {
            environment.Report(new EngineError(StackExhaustedError));
        }

        if (map is not null)
        {
            if (source.Operator.ClassNo == ScalarClassNo.Identifier
                && ((IdentifierOperator)source.Operator).Value.Kind == ValueReferenceKind.Variable
                && map.NestedSource() is { } nested)
            {
                return Copy(nested, arena, NestedMapOf(map), null, environment);
            }

            if (source.Operator.ClassNo == TableClassNo && ((ITableOperator)source.Operator).Table is { } table)
            {
                map.PrepareTableCopy(table, arena);
            }
        }

        var copy = new BoundExpression(source.Operator, new BoundExpression?[source.Children.Length]);
        if (replacements is not null && replacements.ContainsKey(source))
        {
            replacements[source] = copy;
        }

        CopyChildren(source, copy, arena, map, replacements, environment);
        copy.Operator = source.Operator.Copy(arena, map, environment);
        copy.Operator.AfterCopy(copy);
        if (map is not null)
        {
            if (source.Operator.ClassNo == LocatorClassNo)
            {
                RebindLocator(source, copy, map);
            }

            if (source.Operator.ClassNo == CursorClassNo)
            {
                RebindCursor(source, copy, map);
            }
        }

        return copy;
    }

    private static void CopyChildren(
        BoundExpression source,
        BoundExpression copy,
        object arena,
        ValueReferenceMap? map,
        IDictionary<BoundExpression, BoundExpression>? replacements,
        ICopyEnvironment environment)
    {
        for (var index = 0; index < source.Children.Length; index++)
        {
            var restricted = map is not null && source.Operator.ClassNo == RestrictedChildrenClassNo && (uint)(index - 1) <= 1;
            if (restricted)
            {
                map!.State = RestrictedState;
            }

            if (source.Children[index] is { } child)
            {
                copy.Children[index] = Copy(child, arena, map, replacements, environment);
            }

            if (restricted)
            {
                map!.State = 0;
            }
        }
    }

    private static ValueReferenceMap NestedMapOf(ValueReferenceMap map)
    {
        var nested = map.CreateNestedMap();
        nested.Flags |= NestedFlag;
        nested.State = map.State;
        nested.Reference = map.Reference;
        if ((map.Flags & CarriedFlag) != 0)
        {
            nested.Flags |= CarriedFlag;
        }

        return nested;
    }

    private static void RebindLocator(BoundExpression source, BoundExpression copy, ValueReferenceMap map)
    {
        if (source.Operator is not ILocatorTableOperator locator)
        {
            return;
        }

        if ((locator.Table!.TableFlags & LocatorTableFlag) == 0 || !locator.HasSecondReference || map.NestedSource() is not { } nested)
        {
            return;
        }

        var variable = (VariableValueReference)((IdentifierOperator)nested.Operator).Value;
        var table = ((ITableOperator)copy.Operator).Table!;
        if ((variable.VariableBits & SessionObjectBit) != 0)
        {
            table.AttachSessionObject();
        }
        else
        {
            table.RebindTableVariable(variable.Name);
        }
    }

    private static void RebindCursor(BoundExpression source, BoundExpression copy, ValueReferenceMap map)
    {
        if ((((ICursorTableOperator)source.Operator).CursorFlags & CursorFlag) == 0)
        {
            return;
        }

        var holder = source.Children[0]!;
        if (holder.Operator.ClassNo == CursorClassNo)
        {
            holder = holder.Children[0]!;
        }

        var table = ((ITableOperator)holder.Operator).Table!;
        var mapped = map.MapTable(table);
        var binding = table.Binding!;
        var origin = binding.Source.SourceKind != DescriptorSourceKind ? binding.Source.DefaultReference : binding.Reference;
        mapped.Binding!.Reference = map.MapReference(origin);
        mapped.SetExpression(copy);
    }
}
