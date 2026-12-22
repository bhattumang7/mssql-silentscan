namespace SilentScan.Core.Optimizer.Ir;

public sealed class SelectFrame(NameLookupScope? outer)
{
    public NameLookupScope? Outer { get; } = outer;

    public ColumnNameSpace? NameSpace { get; set; }

    public int State { get; set; }

    public bool HasParent { get; init; }

    public byte Byte54 { get; set; }

    public byte Byte55 { get; set; }

    public byte Byte56 { get; set; }

    public ColumnNameSpace? ModificationTargetSpace { get; set; }

    public bool UngroupedColumn { get; set; }

    public BoundExpression? CreatedGrouping { get; set; }

    public BoundExpression? Grouping { get; set; }
}
