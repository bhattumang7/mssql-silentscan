namespace SilentScan.Core.Optimizer.Ir;

public readonly record struct IdentifierBatchFacts(
    byte ReferenceKind,
    int CompatibilityLevel,
    int OptimizerMode,
    uint ColumnFlags,
    int OptimizerVersion,
    uint OptimizerVersionFlags,
    byte ReferenceRestrictionByte);

public static class IdentifierBatchSupport
{
    public const int Supported = 0x1f;

    private const byte TableKind = 0x2f;

    private const byte MetadataKind = 0x23;

    private const byte SecondMetadataKind = 0x2e;

    private const byte RestrictedKind = 0x30;

    private const int TableKindMinimumCompatibility = 130;

    private const int TableKindAllowedMode = 6;

    private const uint RefusedColumnFlag = 0x40000;

    private const int RestrictionMinimumVersion = 0x106;

    private const uint RestrictionVersionFlag = 0x20;

    public static int Of(IdentifierBatchFacts facts, Func<bool> typeAllowsScalarExpressions)
    {
        ArgumentNullException.ThrowIfNull(typeAllowsScalarExpressions);
        var kind = facts.ReferenceKind;
        if (kind == TableKind)
        {
            if (facts.CompatibilityLevel < TableKindMinimumCompatibility && facts.OptimizerMode != TableKindAllowedMode)
            {
                return 0;
            }
        }
        else if (kind is 0x37 or 0x34 or 0x36 or 0x35 or 0x24 or 0x39 or 0x3a or 0x3b)
        {
            return 0;
        }

        if (kind is MetadataKind or SecondMetadataKind && (facts.ColumnFlags & RefusedColumnFlag) != 0)
        {
            return 0;
        }

        if (facts.OptimizerVersion >= RestrictionMinimumVersion
            && (facts.OptimizerVersionFlags & RestrictionVersionFlag) != 0
            && kind == RestrictedKind
            && facts.ReferenceRestrictionByte != 0)
        {
            return 0;
        }

        return typeAllowsScalarExpressions() ? Supported : 0;
    }
}
