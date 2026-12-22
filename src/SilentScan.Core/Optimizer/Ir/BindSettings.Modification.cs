namespace SilentScan.Core.Optimizer.Ir;

public sealed partial class BindSettings
{
    public bool KeepsBindingAfterErrors { get; init; }

    public bool InternalExecution { get; init; }

    public bool InternalColumnAssignment { get; init; }

    public bool DbccRowsetValidation { get; init; }

    public bool DbccIndexedViewValidation { get; init; }

    public bool HasSecurityPolicies { get; init; }

    public bool? LargeLiteralOption { get; init; }

    public bool ValidatesDataTiering { get; init; }

    public bool AddsRowCountTop { get; init; }

    public bool RaisesHistoryRetentionModification { get; init; }

    public bool AllowsAppendOnlyModification { get; init; }

    public bool SuppressesHistoryCapture { get; init; }

    public bool SpecialModificationSource { get; init; }

    public bool SkipsTriggerTargetCheck { get; init; }

    public bool InDmlTrigger { get; init; }

    public bool TriggerTargetIsFileTable { get; init; }

    public TableUpdateFacts TargetFacts { get; init; } = new();
}
