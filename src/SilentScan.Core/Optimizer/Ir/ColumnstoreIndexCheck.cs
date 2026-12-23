using SilentScan.Core.TypeInference;

namespace SilentScan.Core.Optimizer.Ir;

public sealed class ColumnstoreIndexCheck(DdlStatementBinder binder, StringComparer names, TableDefineState state)
{
    private const int MultipleColumnstoreIndexes = 35339;

    private const int UnsupportedColumnType = 35343;

    private const int ComputedColumn = 35307;

    private const int ComputedLargeColumn = 35389;

    public void Check(IReadOnlyList<PendingConstraint> constraints)
    {
        ArgumentNullException.ThrowIfNull(constraints);
        ConstraintIndexShape? clusteredKey = null;
        var columnstoreCreated = false;
        foreach (var constraint in constraints)
        {
            if (constraint.Index is not { } index)
            {
                continue;
            }

            var clustered = IsClustered(constraint);
            if (index.Columnstore)
            {
                CheckColumns(index, clustered, clusteredKey);
                if (columnstoreCreated)
                {
                    throw binder.Raise(MultipleColumnstoreIndexes, 1);
                }

                columnstoreCreated = true;
            }

            if (clustered)
            {
                clusteredKey = index;
            }
        }
    }

    public void CheckAddedColumns(IEnumerable<DefinedColumn> added, bool hasNonclusteredIndex)
    {
        ArgumentNullException.ThrowIfNull(added);
        foreach (var column in added)
        {
            if (hasNonclusteredIndex && column.IsLargeObject)
            {
                throw DdlStatementBinder.NotPorted("ColumnstoreLobTableFlag");
            }

            CheckType(column, lobsAllowed: true);
            CheckComputed(column, clustered: true);
        }
    }

    private static bool IsClustered(PendingConstraint constraint) => (constraint.Flags & PendingConstraintOptions.Clustered) != 0;

    private void CheckColumns(ConstraintIndexShape index, bool clustered, ConstraintIndexShape? clusteredKey)
    {
        var columns = clustered
            ? state.Columns.OrderBy(column => column.ColumnId).OrderByDescending(column => column is { Computed: true, Persisted: false }).ToList()
            : Resolve(index);
        foreach (var column in columns)
        {
            CheckType(column, clustered);
            CheckComputed(column, clustered);
        }

        if (clustered || clusteredKey is null)
        {
            return;
        }

        var carried = Resolve(clusteredKey);
        foreach (var column in carried)
        {
            CheckType(column, lobsAllowed: false);
        }

        if (carried.Find(column => column.Computed) is { } computed)
        {
            throw binder.Raise(ComputedColumn, 3, computed.Name);
        }
    }

    private List<DefinedColumn> Resolve(ConstraintIndexShape index) =>
        index.Keys.Select(key => state.FindColumn(key.Name, names)).OfType<DefinedColumn>().ToList();

    private void CheckComputed(DefinedColumn column, bool clustered)
    {
        if (!column.Computed)
        {
            return;
        }

        if (!clustered || column.Persisted)
        {
            throw binder.Raise(ComputedColumn, 1, column.Name);
        }

        if (column.IsLargeObject)
        {
            throw binder.Raise(ComputedLargeColumn, 1, column.Name);
        }
    }

    private void CheckType(DefinedColumn column, bool lobsAllowed)
    {
        if (lobsAllowed && column.Type.Xvt == TdsTypeCode.Json)
        {
            throw DdlStatementBinder.NotPorted("ColumnstoreJsonFeatureSwitch");
        }

        if (lobsAllowed && column.SqlType.Category is SqlTypeCategory.Geometry or SqlTypeCategory.Geography)
        {
            throw DdlStatementBinder.NotPorted("ColumnstoreSpatialBatchMode");
        }

        var supported = column.Type.Xvt switch
        {
            TdsTypeCode.UniqueIdentifier or TdsTypeCode.Date or TdsTypeCode.Time or TdsTypeCode.DateTime2 or TdsTypeCode.DateTimeOffset
                or TdsTypeCode.TinyInt or TdsTypeCode.SmallInt or TdsTypeCode.SqlInt or TdsTypeCode.SmallDateTime or TdsTypeCode.Real
                or TdsTypeCode.Money or TdsTypeCode.DateTime or TdsTypeCode.SqlFloat or TdsTypeCode.Bit or TdsTypeCode.SqlDecimal
                or TdsTypeCode.Numeric or TdsTypeCode.SmallMoney or TdsTypeCode.BigInt or TdsTypeCode.Binary or TdsTypeCode.SqlChar
                or TdsTypeCode.NChar => true,
            TdsTypeCode.VarBinary or TdsTypeCode.VarChar or TdsTypeCode.NVarChar => lobsAllowed || !column.IsLargeObject,
            _ => false,
        };
        if (!supported)
        {
            throw binder.Raise(UnsupportedColumnType, 1, column.Name);
        }
    }
}
