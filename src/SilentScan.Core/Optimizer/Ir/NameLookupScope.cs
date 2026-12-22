namespace SilentScan.Core.Optimizer.Ir;

public sealed class NameLookupScope
{
    public const int NameSpaceFreeKind = 0xe;

    private const byte AlternateNameSpacesBit = 0x10;

    private const byte NameSpaceHiddenBit = 1;

    private const byte StopsOutwardSearchBit = 0x40;

    private const byte KeepsOwnColumnBit = 0x80;

    private const int RetryCompatibilityLevel = 100;

    private const int AmbiguousOuterError = 4115;

    private const int InvalidOuterError = 4195;

    public required ColumnLookupSession Session { get; init; }

    public int Kind { get; init; }

    public ColumnNameSpace? NameSpace { get; init; }

    public ColumnNameSpace? FirstAlternate { get; init; }

    public ColumnNameSpace? SecondAlternate { get; init; }

    public byte Flags54 { get; init; }

    public byte Flags56 { get; init; }

    public byte Flags57 { get; init; }

    public NameLookupScope? Parent { get; init; }

    private bool HidesNameSpace => Kind == NameSpaceFreeKind || (Flags57 & NameSpaceHiddenBit) != 0;

    public ColumnLookupStatus LookupColumn(int attribute, ColumnQualifier qualifier, string name, LookupResult result)
    {
        ArgumentNullException.ThrowIfNull(name);
        ArgumentNullException.ThrowIfNull(result);
        if (qualifier.IsUnqualified && name.Length == 0)
        {
            return ColumnLookupStatus.Missing;
        }

        var searched = NameSpace;
        var fromSecondAlternate = false;
        if ((Flags56 & AlternateNameSpacesBit) != 0)
        {
            if (FirstAlternate is not null)
            {
                searched = FirstAlternate;
            }
            else if (SecondAlternate is not null)
            {
                searched = SecondAlternate;
                fromSecondAlternate = true;
            }
        }

        var status = searched is null || HidesNameSpace
            ? ColumnNameSpace.EmptyStatus(qualifier)
            : searched.LookupLocal(attribute, qualifier, name, result);

        if (status is ColumnLookupStatus.Ambiguous or ColumnLookupStatus.Found)
        {
            RecordFound(result, fromSecondAlternate);
            return status;
        }

        return SearchOutward(attribute, qualifier, name, result, status);
    }

    private void RecordFound(LookupResult result, bool fromSecondAlternate)
    {
        if (fromSecondAlternate && (Flags54 & KeepsOwnColumnBit) == 0)
        {
            var source = result.RequireColumn().TableColumn();
            var table = source.OwnerTable?.LoadSource
                ?? throw new InvalidOperationException("A rebound column has no source table.");
            result.Column = Session.ReferenceColumn(table, source.ColumnId());
            return;
        }

        var column = result.RequireColumn();
        column.Owner ??= this;
    }

    private ColumnLookupStatus SearchOutward(int attribute, ColumnQualifier qualifier, string name, LookupResult result, ColumnLookupStatus status)
    {
        if (!qualifier.IsUnqualified && status == ColumnLookupStatus.Missing)
        {
            return status;
        }

        if (Parent is null || (Flags54 & StopsOutwardSearchBit) != 0)
        {
            return status;
        }

        var outer = Parent.LookupColumn(attribute, qualifier, name, result);
        status = (ColumnLookupStatus)Math.Max((int)status, (int)outer);
        if (!HidesNameSpace || status is ColumnLookupStatus.Ambiguous or ColumnLookupStatus.Found)
        {
            return status;
        }

        var own = NameSpace ?? throw new InvalidOperationException("The environment has no name space to verify against.");
        if (own.LookupLocal(attribute, qualifier, name, result) is not (ColumnLookupStatus.Ambiguous or ColumnLookupStatus.Found))
        {
            return status;
        }

        var number = Kind == NameSpaceFreeKind ? AmbiguousOuterError : InvalidOuterError;
        Session.Errors.Report(new EngineError(number, 15, 1, name) { Line = 0 });
        Session.Errors.Report(new EngineError(AmbiguousOuterError, 25, 1, name) { Line = 0 });
        return status;
    }

    public ColumnLookupStatus LookupFixedId(int attribute, ColumnQualifier qualifier, string name, LookupResult result)
    {
        var status = LookupColumn(attribute, qualifier, name, result);
        if (status is ColumnLookupStatus.Ambiguous or ColumnLookupStatus.Found || qualifier.Kind != 0 || qualifier.Name is null)
        {
            return status;
        }

        if (status > ColumnLookupStatus.OtherQualifier && Session.CompatibilityLevel >= RetryCompatibilityLevel)
        {
            return status;
        }

        if (!Session.TryFindTableId(qualifier.Name, out var databaseId, out var objectId, out var unresolvedHere, out var number) || unresolvedHere)
        {
            return status;
        }

        var second = LookupColumn(attribute, qualifier.WithObject(databaseId, objectId, number), name, result);
        return (ColumnLookupStatus)Math.Max((int)status, (int)second);
    }
}
