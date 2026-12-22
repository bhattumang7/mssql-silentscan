namespace SilentScan.Core.Optimizer.Ir;

public static class ComparisonTraits
{
    public const int BinaryIsKind = 0xc0;

    private const byte ByteOrderedFlag = 8;

    private const byte NullTypeCode = 0x1f;

    private const int NotEqualKind = OperatorTypeCallbacks.NotEqualKind;

    public static bool IsNullSafe(int kind) =>
        kind is OperatorTypeCallbacks.IsKind or OperatorTypeCallbacks.IsNotKind or BinaryIsKind;

    public static TypeInfo ResultType(int kind) =>
        TypeInfoConstruction.Create(TdsTypeCode.Bit, kind is not (OperatorTypeCallbacks.IsKind or OperatorTypeCallbacks.IsNotKind));

    public static TypeInfo? UdtOperatorResult(int kind, TypeInfo udtType, TypeInfo otherType, bool vectorsAllowed, Func<int, bool> validCollation)
    {
        var allowed = ComparableTypes.IsComparable(udtType, vectorsAllowed, validCollation);
        if (!allowed)
        {
            var byteOrdered = udtType.Xvt == TdsTypeCode.UserDefined && (udtType.Flags & ByteOrderedFlag) != 0;
            var nullTest = kind is OperatorTypeCallbacks.IsKind or OperatorTypeCallbacks.IsNotKind;
            allowed = (byteOrdered && (nullTest || kind is OperatorTypeCallbacks.EqualKind or NotEqualKind))
                || (nullTest && otherType.Xvt == NullTypeCode);
        }

        return allowed ? TypeInfoConstruction.Create(TdsTypeCode.Bit, true) : null;
    }

    public static bool DeriveIgnoreForAncestors(BoundExpression node, Func<BoundExpression, bool> childProperty)
    {
        ArgumentNullException.ThrowIfNull(node);
        ArgumentNullException.ThrowIfNull(childProperty);
        return node.Operator.IgnoredByAncestors || node.Children.Any(child => child is not null && childProperty(child));
    }
}
