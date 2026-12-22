namespace SilentScan.Core.Optimizer.Ir;

public sealed record ComparisonShowplanElement(string CompareOp, bool SingleByteText, IReadOnlyList<object> Elements);

public static class ComparisonShowplan
{
    private const int LeftNullTest = 8;

    private const int RightNullTest = 0x10;

    public static ComparisonShowplanElement Build(int kind, Func<int, object?> renderChild)
    {
        ArgumentNullException.ThrowIfNull(renderChild);
        var name = NameOf(kind);
        var elements = new List<object>();
        if (kind != RightNullTest && renderChild(0) is { } first)
        {
            elements.Add(first);
        }

        if (kind != LeftNullTest && renderChild(1) is { } second)
        {
            elements.Add(second);
        }

        return new ComparisonShowplanElement(name, name.All(c => (c & 0xff00) == 0), elements);
    }

    private static string NameOf(int kind) => kind switch
    {
        BoundComparison.LessKind => "LT",
        OperatorTypeCallbacks.EqualKind => "EQ",
        BoundComparison.LessOrEqualKind => "LE",
        BoundComparison.GreaterKind => "GT",
        OperatorTypeCallbacks.NotEqualKind => "NE",
        BoundComparison.GreaterOrEqualKind => "GE",
        LeftNullTest or RightNullTest or 0x18 => "IS NULL",
        0x20 => "ONE NULL",
        OperatorTypeCallbacks.IsNotKind => "IS NOT",
        0x40 => "BOTH NULL",
        OperatorTypeCallbacks.IsKind => "IS",
        ComparisonTraits.BinaryIsKind => "BINARY IS",
        _ => throw new NotSupportedException($"showplan name of comparison {kind}"),
    };
}
