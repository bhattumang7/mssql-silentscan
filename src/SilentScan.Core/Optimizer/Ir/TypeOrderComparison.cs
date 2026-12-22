using SilentScan.Core.Rules;

namespace SilentScan.Core.Optimizer.Ir;

public static class TypeOrderComparison
{
    private const int LastClassPrecedence = 0xb;

    public static int Compare(TypeInfo first, TypeInfo second)
    {
        var firstOrdinal = first.Ordinal ?? throw new ArgumentOutOfRangeException(nameof(first));
        var secondOrdinal = second.Ordinal ?? throw new ArgumentOutOfRangeException(nameof(second));
        var firstPrecedence = ConversionTables.Precedence(firstOrdinal);
        var secondPrecedence = ConversionTables.Precedence(secondOrdinal);
        if (firstPrecedence <= LastClassPrecedence && secondPrecedence <= LastClassPrecedence)
        {
            if (firstPrecedence == secondPrecedence)
            {
                return 0;
            }

            if (ConversionTables.IsString(firstOrdinal) && ConversionTables.IsString(secondOrdinal))
            {
                return 0;
            }

            if (ConversionTables.IsWideString(firstOrdinal) && ConversionTables.IsWideString(secondOrdinal))
            {
                return 0;
            }

            if (ConversionTables.IsBinary(firstOrdinal) && ConversionTables.IsBinary(secondOrdinal))
            {
                return 0;
            }
        }

        if (firstPrecedence < secondPrecedence)
        {
            return -1;
        }

        return firstPrecedence == secondPrecedence ? 0 : 1;
    }
}
