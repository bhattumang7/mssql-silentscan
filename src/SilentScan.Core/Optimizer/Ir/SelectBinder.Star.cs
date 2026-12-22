using SilentScan.Core.Optimizer.Ir.Operators;

namespace SilentScan.Core.Optimizer.Ir;

public sealed partial class SelectBinder
{
    private const int UnmatchedStarPrefix = 107;

    private const int UnmatchedPrefixSeverity = 15;

    private const int NoTableToSelectFrom = 263;

    private const int StarReason = 0x11;

    private const byte EmptyNameSpaceBit = 4;

    private const byte ExpandedElementBit = 4;

    internal IReadOnlyList<BoundExpression> ExpandStar(StarElementOperator star, SelectFrame frame)
    {
        if (query.ViewBlockReason == -1)
        {
            query.ViewBlockReason = StarReason;
        }

        var columns = star.Prefix.Count == 0
            ? frame.NameSpace is { } space ? ColumnList(space, false) : null
            : PrefixedColumnList(star, frame);
        if (columns is null)
        {
            throw new NotSupportedException("star with no columns");
        }

        var scope = new NameLookupScope { Session = lookup, NameSpace = frame.NameSpace, Parent = frame.Outer };
        foreach (var column in columns)
        {
            column.Owner ??= scope;
        }

        return [.. columns.Select(column => StarElement(column, star.LineNumber))];
    }

    private BoundExpression StarElement(ValueReference column, uint line)
    {
        var bound = column as TableColumnValueReference ?? throw new NotSupportedException("star column that is not a table column");
        var identifier = new IdentifierOperator(Arena, bound.Type, line, bound) { Coercibility = ImplicitLabel };
        var value = new ComputedValueReference(bound.Name, 0, false) { NameOrigin = ExpandedElementBit };
        return new BoundExpression(new SelectElementOperator(Arena, line, value), new BoundExpression(identifier));
    }

    private List<ValueReference>? ColumnList(ColumnNameSpace space, bool nullExtended)
    {
        var columns = new List<ValueReference>();
        AddStarColumns(space, nullExtended, columns);
        return columns.Count == 0 ? null : columns;
    }

    private void AddStarColumns(ColumnNameSpace space, bool nullExtended, List<ValueReference> columns)
    {
        switch (space)
        {
            case JoinNameSpace join:
                AddStarColumns(join.Left, nullExtended || join.JoinType is JoinNameSpace.ExtendsLeftType or JoinNameSpace.ExtendsBothType, columns);
                AddStarColumns(join.Right, nullExtended || join.JoinType is JoinNameSpace.ExtendsRightType or JoinNameSpace.ExtendsBothType, columns);
                return;
            case BoundTableNameSpace or BoundViewNameSpace:
                var table = (RelationNameSpace)space;
                AddTableColumns(table.Table ?? throw new NotSupportedException("relation without a table"), nullExtended, columns);
                return;
            default:
                throw new NotSupportedException($"star columns of {space.GetType().Name}");
        }
    }

    private void AddTableColumns(TableBinding table, bool nullExtended, List<ValueReference> columns)
    {
        if (!lookup.Declared.TryGetValue(table, out var declared))
        {
            throw new NotSupportedException("star over a table with no declared columns");
        }

        table.SelectAll = true;
        var hasColumnSet = declared.Any(column => column.IsColumnSet);
        for (var ordinal = 0; ordinal < declared.Count; ordinal++)
        {
            if (declared[ordinal].IsHidden)
            {
                continue;
            }

            if (hasColumnSet && declared[ordinal].IsSparse)
            {
                continue;
            }

            if (lookup.BaseColumn(table, ordinal) is not { } column)
            {
                continue;
            }

            if (nullExtended)
            {
                column.MarkNullExtended();
            }

            columns.Add(column);
        }
    }

    private List<ValueReference>? PrefixedColumnList(StarElementOperator star, SelectFrame frame)
    {
        var parts = star.Prefix;
        if (parts.Count > 2)
        {
            throw new NotSupportedException("star prefix with a database or server part");
        }

        var prefix = new ObjectNameParts(null, null, parts.Count == 2 ? parts[0] : null, parts[^1], parts.Count);
        var qualifier = new ColumnQualifier(0, 0, prefix, 0, 0, 0, 0);
        var found = InScopes(frame, qualifier);
        if (found is not null)
        {
            return found;
        }

        var qualified = $"{prefix.Schema ?? "dbo"}.{prefix.ObjectName}";
        var named = session.Catalog.Access is Catalog.ScannedCatalogAccess access ? access.FindObject(qualified) : null;
        if (named is not null)
        {
            found = InScopes(frame, qualifier.WithObject(named.DatabaseId, named.ObjectId, 0));
            if (found is not null)
            {
                return found;
            }
        }

        Fail(UnmatchedStarPrefix, UnmatchedPrefixSeverity, star.LineNumber, string.Join('.', parts));
        throw new EngineErrorException(UnmatchedStarPrefix);
    }

    private List<ValueReference>? InScopes(SelectFrame frame, ColumnQualifier qualifier)
    {
        if (frame.NameSpace is { } local && PrefixedColumns(local, qualifier) is { } columns)
        {
            return columns;
        }

        for (var scope = frame.Outer; scope is not null; scope = scope.Parent)
        {
            if (scope.NameSpace is { } outer && PrefixedColumns(outer, qualifier) is { } outerColumns)
            {
                return outerColumns;
            }
        }

        return null;
    }

    private List<ValueReference>? PrefixedColumns(ColumnNameSpace space, ColumnQualifier qualifier)
    {
        if ((space.StateFlags & EmptyNameSpaceBit) != 0)
        {
            return null;
        }

        switch (space)
        {
            case JoinNameSpace join:
                var second = false;
                var columns = PrefixedColumns(join.Left, qualifier);
                if (columns is null)
                {
                    columns = PrefixedColumns(join.Right, qualifier);
                    second = true;
                }

                var inner = second
                    ? join.JoinType is JoinNameSpace.ExtendsRightType or JoinNameSpace.ExtendsBothType
                    : join.JoinType is JoinNameSpace.ExtendsLeftType or JoinNameSpace.ExtendsBothType;
                if (columns is not null && inner)
                {
                    columns.ForEach(column => column.MarkNullExtended());
                }

                return columns;
            case BoundTableNameSpace or BoundViewNameSpace:
                var table = (RelationNameSpace)space;
                if (qualifier.Kind == ColumnQualifier.ObjectIdKind && table.Alias is not null
                    && table.Table is { } aliased && aliased.IsSameObject((ushort)qualifier.Word8, qualifier.WordC, (ushort)qualifier.Word10))
                {
                    throw new NotSupportedException("prefixed star retry by object id over an aliased table");
                }

                return table.MatchesPrefix(qualifier) ? ColumnList(table, false) : null;
            default:
                throw new NotSupportedException($"prefixed star over {space.GetType().Name}");
        }
    }

    private void Fail(int number, int severity, uint line, params object[] arguments) =>
        session.Report(new EngineError(number, severity, 1, arguments) { Line = line });
}
