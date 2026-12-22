namespace SilentScan.Core.Optimizer.Ir;

public sealed partial class QueryBindState
{
    public TableBinding? TargetObject { get; set; }

    public TableBinding? TargetTable { get; set; }

    public byte RowsetValidationFlags { get; set; }

    public byte ModificationFlags { get; set; }

    public bool TargetIgnoresConstraints { get; set; }

    public uint LastReferenceNumber { get; set; }

    public bool BindingModificationTarget { get; set; }
}
