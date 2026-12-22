namespace SilentScan.Core.Optimizer.Ir;

public readonly record struct SynonymBinding<TName>(int ObjectTypeCode, TName TargetName);

public static class ParsedObjectName
{
    public const int SynonymTypeCode = 0x4e53;

    public static bool IsBoundViaSynonym<TName>(SynonymBinding<TName>? binding) =>
        binding is { ObjectTypeCode: SynonymTypeCode };

    public static TName Of<TName>(SynonymBinding<TName>? binding, TName ownName) =>
        IsBoundViaSynonym(binding) ? binding!.Value.TargetName : ownName;
}
