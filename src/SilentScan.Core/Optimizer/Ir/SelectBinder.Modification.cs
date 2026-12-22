using SilentScan.Core.Catalog;
using SilentScan.Core.Optimizer.Ir.Operators;

namespace SilentScan.Core.Optimizer.Ir;

public sealed record ModificationSource(BoundExpression Tree, ColumnNameSpace TargetSpace, ColumnNameSpace Scope, bool FoundById);

public sealed record ModificationTarget(TableBinding Table, TargetCopyNameSpace Space, TargetCopyMap Map)
{
    public TableBinding ReadCursorOf(TableBinding table) =>
        Map.SourceOf(table) ?? throw new NotSupportedException("a data modification target without a read cursor");
}

public sealed partial class SelectBinder
{
    private const int AmbiguousTarget = 8154;

    private const int SourceState = 1;

    private const int FilterState = 5;

    private const int FoundInSource = 2;

    private const int FoundByExposedName = 3;

    private const int AmbiguousStatus = 1;

    private const uint ViewTargetKind = 7;

    private const byte UsedTargetNameSpaceBit = 1;

    private const byte CaptureQueryBit = 4;

    private const byte TargetQueryBit = 0x10;

    private const byte RowsetValidationBit = 0x20;

    private const byte IndexedViewValidationBit = 0x40;

    private const byte StretchByte21EBit = 0x80;

    private const byte StretchByte21FBit = 4;

    private const ulong IgnoreConstraintsHint = 0x200000;

    public TableBinding BindModification(BoundExpression tree)
    {
        ArgumentNullException.ThrowIfNull(tree);
        query.ClassNo = tree.Operator.ClassNo;
        if (session.Settings.DbccRowsetValidation)
        {
            query.RowsetValidationFlags |= RowsetValidationBit;
        }

        if (session.Settings.DbccIndexedViewValidation)
        {
            query.RowsetValidationFlags |= IndexedViewValidationBit;
        }

        if (session.Settings.WarehouseInstance)
        {
            throw new NotSupportedException("data modification binding on a warehouse instance");
        }

        var statement = tree.Children[0]!;
        BindOperator(tree, new SelectFrame(null));
        AbandonAfterErrors();
        PrepareForOptimization(tree);
        return ((ModificationOperator)statement.Operator).Target!;
    }

    internal ModificationSource BindFromAndTarget(BoundExpression? source, BoundExpression target, SelectFrame frame)
    {
        var operation = (GetOperator)target.Operator;
        ColumnNameSpace? sourceSpace = null;
        if (source is not null)
        {
            var sourceFrame = new SelectFrame(null) { State = SourceState };
            BindOperator(source, sourceFrame);
            AbandonAfterErrors();
            sourceSpace = sourceFrame.NameSpace ?? throw new NotSupportedException("a data modification source without a name space");
            if (LookupTarget(sourceSpace, operation) is { } found)
            {
                frame.NameSpace = sourceSpace;
                return new ModificationSource(source, found.Space, sourceSpace, found.ById);
            }
        }

        var targetFrame = new SelectFrame(null) { State = SourceState };
        query.BindingModificationTarget = true;
        BindOperator(target, targetFrame);
        query.BindingModificationTarget = false;
        AbandonAfterErrors();
        var targetSpace = targetFrame.NameSpace ?? throw new NotSupportedException("a data modification target without a name space");
        if (source is null)
        {
            frame.NameSpace = targetSpace;
            return new ModificationSource(target, targetSpace, targetSpace, false);
        }

        var join = new BoundExpression(new JoinOperator(Arena, BoundJoinType.TargetSource, source.Operator.LineNumber), target, source, null);
        JoinBinding.BindSelf(join, new JoinFacts(BoundJoinType.TargetSource), this, frame, sourceSpace, targetSpace);
        return new ModificationSource(join, targetSpace, frame.NameSpace!, false);
    }

    private (RelationNameSpace Space, bool ById)? LookupTarget(ColumnNameSpace source, GetOperator target)
    {
        var byName = new ColumnQualifier(0, 0, target.Name, 0, 0, 0, 0);
        var (status, found) = DuplicateTableCheck.LookupTable(source, relation => relation.MatchesPrefix(byName) ? FoundByExposedName : 0);
        if (status != FoundByExposedName)
        {
            var access = session.Catalog.Access as ScannedCatalogAccess ?? throw new NotSupportedException("binding without catalog access");
            if (access.FindObject(target.QualifiedName) is { } item)
            {
                if (target.Name.ObjectName!.StartsWith('#'))
                {
                    throw new NotSupportedException("a temporary table as a data modification target of a FROM clause");
                }

                (status, found) = LookupById(source, item, false);
                if (status != FoundInSource)
                {
                    (status, found) = LookupById(source, item, true);
                }
            }
        }

        if (status == AmbiguousStatus)
        {
            session.Report(new EngineError(AmbiguousTarget, ErrorSeverity, 1, target.Name.ObjectName!) { Line = target.LineNumber });
            throw new EngineErrorException(AmbiguousTarget);
        }

        return status == 0 ? null : (found!, status == FoundInSource);
    }

    private static (int Status, RelationNameSpace? Found) LookupById(ColumnNameSpace source, ICatalogObject item, bool renamed) =>
        DuplicateTableCheck.LookupTable(
            source,
            relation => relation.Table is { } table
                && (relation.Alias is not null || table.ExposedName is not null) == renamed
                && table.IsSameObject((ushort)item.DatabaseId, item.ObjectId, 0)
                    ? FoundInSource
                    : 0);

    internal ModificationTarget CopyTarget(ModificationSource bound, SelectFrame frame)
    {
        var space = bound.TargetSpace as DatabaseTableNameSpace
            ?? throw new NotSupportedException($"the copy of a {bound.TargetSpace.GetType().Name} as a data modification target");
        var source = FindTableSource(bound.Tree, space.Table ?? throw new NotSupportedException("a data modification target without a table"))
            ?? throw new NotSupportedException("a data modification target that is not a table reference");
        var map = new TargetCopyMap(query, lookup);
        map.Flags |= TargetCopyMap.SharedObjectsBit;
        map.Flags |= TargetCopyMap.PassThroughBit;
        var copy = ExpressionCopier.Copy(source, Arena, map, null, new TargetCopyEnvironment(session));
        map.Flags = (byte)(map.Flags & ~TargetCopyMap.SharedObjectsBit);
        var table = ((GetOperator)copy.Operator).Table!;
        var copySpace = TargetCopyNameSpace.Create(lookup, space, map, table, bound.FoundById);
        space.StateFlags |= UsedTargetNameSpaceBit;
        query.TargetObject = table;
        frame.ModificationTargetSpace = copySpace;
        return new ModificationTarget(table, copySpace, map);
    }

    private static BoundExpression? FindTableSource(BoundExpression node, TableBinding table) =>
        node.Operator is GetOperator get && ReferenceEquals(get.Table, table)
            ? node
            : node.Children.Select(child => child is null ? null : FindTableSource(child, table)).FirstOrDefault(found => found is not null);

    internal void AbandonAfterErrors()
    {
        if (!HasErrors)
        {
            return;
        }

        if (session.Settings.KeepsBindingAfterErrors)
        {
            throw new NotSupportedException("binding a data modification statement past an error");
        }

        StopOnErrors();
    }

    internal BoundExpression BindModificationFilter(BoundExpression predicate, SelectFrame frame)
    {
        frame.State = FilterState;
        var bound = BindScalar(predicate, frame, SelectScalarBinding.NoContext);
        AbandonAfterErrors();
        return bound;
    }

    internal BoundExpression AddModificationTop(BoundExpression tree)
    {
        if (session.Settings.AddsRowCountTop)
        {
            throw new NotSupportedException("a row count TOP in a data modification statement");
        }

        return new BoundExpression(new GroupByOperator(Arena, BoundClassCode.GroupBy, tree.Operator.LineNumber), tree);
    }

    internal TableBinding ChooseTargetTable(ColumnNameSpace targetSpace, bool viewAnchorTarget)
    {
        var tables = TargetTables(targetSpace).ToList();
        if (tables.Count == 0)
        {
            ModificationTargetChecks.ReportNotUpdatable(viewAnchorTarget, 6, session);
        }

        if (tables.Count > 1)
        {
            ModificationTargetChecks.ReportNotUpdatable(viewAnchorTarget, 5, session);
        }

        return tables[0];
    }

    private static IEnumerable<TableBinding> TargetTables(ColumnNameSpace space) => space switch
    {
        JoinNameSpace join => TargetTables(join.Left).Concat(TargetTables(join.Right)),
        TargetCopyNameSpace { Table: { } table } => [table],
        DatabaseTableNameSpace { Table: { } table } => [table],
        _ => throw new NotSupportedException($"target choice over {space.GetType().Name}"),
    };

    internal void CheckDeletedTable(TableBinding table)
    {
        CheckModifiedTable(table, true);
        CheckSpecialTarget(table);
    }

    internal void CheckUpdatedTable(TableBinding table) => CheckModifiedTable(table, false);

    private void CheckSpecialTarget(TableBinding table)
    {
        ModificationTargetChecks.CheckSpecial(table, session.Settings, session);
        StopOnFatal();
        if (table.Kind == ViewTargetKind)
        {
            throw new NotSupportedException("a view or union target of a data modification statement");
        }
    }

    private void CheckModifiedTable(TableBinding table, bool reportsLedgerView)
    {
        if (session.Settings.ValidatesDataTiering && !session.Settings.InternalExecution)
        {
            throw new NotSupportedException("data tiering validation of a data modification target");
        }

        ModificationTargetChecks.CheckModified(table, table.IsTemporalHistory || IsInTemporalPair(table, pair => pair.HistoryTableQualifiedName), reportsLedgerView, session.Settings, session);
        if (!session.Settings.InternalExecution
            && ((table.AttributeByte21E & StretchByte21EBit) != 0 || (table.AttributeByte21F & StretchByte21FBit) != 0))
        {
            throw new NotSupportedException("data modification of a stretched table");
        }
    }

    internal void SetTargetTable(TableBinding table)
    {
        query.TargetTable = table;
        query.ModificationFlags |= TargetQueryBit;
    }

    internal bool CapturesHistory(TableBinding table) =>
        !session.Settings.SuppressesHistoryCapture
        && (table.IsLedgerTable || table.HistoryTableId != 0 || IsInTemporalPair(table, pair => pair.CurrentTableQualifiedName));

    public void PrepareForOptimization(BoundExpression tree)
    {
        ArgumentNullException.ThrowIfNull(tree);
        TablePreparation.Run(tree, query.ClassNo, lookup.CurrentDatabaseNames, session);
    }

    internal void SetUpTargetTable(
        TableBinding table,
        TableBinding readCursor,
        bool capturesOutput,
        BoundExpression? checkedTree,
        TableHintState? targetHints)
    {
        if (table.Remote is not null)
        {
            throw new NotSupportedException("a remote target of a data modification statement");
        }

        TargetHintPropagation.Propagate(targetHints, table, readCursor, () => HasErrors, session);
        StopOnFatal();
        ModificationTargetChecks.CheckSetup(table, query.ClassNo, capturesOutput, session.Settings, session);
        StopOnFatal();
        if ((table.EffectiveHintFlags & IgnoreConstraintsHint) != 0)
        {
            query.TargetIgnoresConstraints = true;
        }

        table.MarkModificationTarget();
        table.AdjustHintsForDmlTable();
        if (table.IsPartitionedViewTarget)
        {
            ModificationTargetChecks.SetUpUnionWriteCursor(table.UnionWriteMembers, session.Settings, session);
            StopOnFatal();
            table.UnionCursorCopy = table.Copy();
        }
        if (checkedTree is not null && CheckOptionSearch.Find(checkedTree, readCursor) is not null)
        {
            throw new NotSupportedException("the check option subquery of a view target");
        }

        for (var ordinal = 0; ordinal < readCursor.ColumnCount; ordinal++)
        {
            if (lookup.CachedColumn(readCursor, ordinal) is TableColumnValueReference column)
            {
                column.MarkedUsed = true;
            }
        }

        TargetHintPropagation.LinkReadCursor(table, readCursor);
        readCursor.AdjustHintsForDmlTable();
        ModificationTargetChecks.CheckReadCursorNoExpand(readCursor, default, session);
    }

    internal void ApplySecurityPolicy()
    {
        if (session.Settings.HasSecurityPolicies)
        {
            throw new NotSupportedException("security policies on a data modification target");
        }
    }

    internal void CheckReadOnlyTarget(TableBinding table) => ModificationTargetChecks.CheckReadOnlyParameter(table, 3, session);

    internal void EnterModification(bool deletesOutput) =>
        query.ModificationFlags = deletesOutput ? (byte)(query.ModificationFlags | CaptureQueryBit) : (byte)(query.ModificationFlags & ~CaptureQueryBit);

    internal void StopAfterStatement() => AbandonAfterErrors();

    internal static void RequireNoHistoryCapture(bool capturesHistory)
    {
        if (capturesHistory)
        {
            throw new NotSupportedException("history capture through the OUTPUT binding");
        }
    }

    internal void RequireNoGeneratedColumnMaintenance(TableBinding table)
    {
        if (table.IsLedgerTable || table.HistoryTableId != 0 || IsInTemporalPair(table, pair => pair.CurrentTableQualifiedName))
        {
            throw new NotSupportedException("auto generated temporal and ledger columns of an update");
        }
    }

    private bool IsInTemporalPair(TableBinding table, Func<TemporalTablePair, string> side)
    {
        var name = table.GetParsedName() ?? throw new NotSupportedException("a data modification target without a name");
        var qualified = $"{name.Schema ?? "dbo"}.{name.ObjectName}";
        var scanned = session.Catalog.Scanned!;
        return scanned.TemporalTablePairs.Any(pair => scanned.IdentifierComparer.Equals(side(pair), qualified));
    }

    internal void FillModificationTop(BoundExpression top, TableBinding table)
    {
        var grouping = ((GroupByOperator)top.Operator).Grouping;
        for (var ordinal = 0; ordinal < table.ColumnCount; ordinal++)
        {
            if (lookup.BaseColumn(table, ordinal) is { } column)
            {
                grouping.Add(column);
            }
        }
    }

    private void StopOnErrors()
    {
        if (HasErrors)
        {
            throw new EngineErrorException(session.Errors.Raised[0].Number);
        }
    }
}
