using SilentScan.Core.Optimizer.Ir;
using SilentScan.Core.TypeInference;

namespace SilentScan.Core.Optimizer.Costing;

public readonly record struct HashKeyColumn(SqlType? Type, bool IsNullable);

public static class HashKeyTypes
{
    private const int FastHashBitBudget = 32;

    public static bool IsFastHash(IReadOnlyList<HashKeyColumn> keys) => IsFastHash(keys, [], singleSided: true);

    public static bool IsFastHash(IReadOnlyList<HashKeyColumn> leftKeys, IReadOnlyList<HashKeyColumn> rightKeys) =>
        IsFastHash(leftKeys, rightKeys, singleSided: false);

    private static bool IsFastHash(IReadOnlyList<HashKeyColumn> leftKeys, IReadOnlyList<HashKeyColumn> rightKeys, bool singleSided)
    {
        var total = 0;
        for (var i = 0; i < leftKeys.Count; i++)
        {
            var left = leftKeys[i];
            HashKeyColumn? right = !singleSided && i < rightKeys.Count ? rightKeys[i] : null;
            if (!TryMaxLengthBytes(left.Type, out var leftBytes))
            {
                return false;
            }

            var maxBytes = leftBytes;
            if (right is not null)
            {
                if (!TryMaxLengthBytes(right.Value.Type, out var rightBytes))
                {
                    return false;
                }

                maxBytes = Math.Max(leftBytes, rightBytes);
            }

            var bits = maxBytes * 8;
            if (left.IsNullable || (right is null && !singleSided) || right?.IsNullable == true)
            {
                bits += 1;
            }

            var type = left.Type!;
            if (type.Category is SqlTypeCategory.NChar or SqlTypeCategory.NVarChar or SqlTypeCategory.NText)
            {
                bits = FastHashBitBudget + 1;
            }
            else if (type.Category is SqlTypeCategory.Char or SqlTypeCategory.VarChar or SqlTypeCategory.Text
                or SqlTypeCategory.Binary or SqlTypeCategory.VarBinary or SqlTypeCategory.Image)
            {
                if (type.Category != SqlTypeCategory.Char || maxBytes > 1)
                {
                    bits = FastHashBitBudget + 1;
                }
                else
                {
                    bits += maxBytes * 8;
                }
            }

            total += bits;
            if (total > FastHashBitBudget)
            {
                return false;
            }
        }

        return true;
    }

    public static bool TryMaxLengthBytes(SqlType? type, out int bytes)
    {
        bytes = 0;
        if (type is null)
        {
            return false;
        }

        bytes = type.Category switch
        {
            SqlTypeCategory.Bit or SqlTypeCategory.TinyInt => 1,
            SqlTypeCategory.SmallInt => 2,
            SqlTypeCategory.Int or SqlTypeCategory.Real or SqlTypeCategory.SmallDateTime or SqlTypeCategory.SmallMoney => 4,
            SqlTypeCategory.Date => 3,
            SqlTypeCategory.BigInt or SqlTypeCategory.Float or SqlTypeCategory.DateTime or SqlTypeCategory.Money or SqlTypeCategory.Timestamp => 8,
            SqlTypeCategory.Time => (type.Scale ?? 7) switch { <= 2 => 3, <= 4 => 4, _ => 5 },
            SqlTypeCategory.DateTime2 => (type.Scale ?? 7) switch { <= 2 => 6, <= 4 => 7, _ => 8 },
            SqlTypeCategory.DateTimeOffset => (type.Scale ?? 7) switch { <= 2 => 8, <= 4 => 9, _ => 10 },
            SqlTypeCategory.UniqueIdentifier => 16,
            SqlTypeCategory.Decimal => DecimalStorageLength.OfPrecision(type.Precision ?? 18),
            SqlTypeCategory.Char or SqlTypeCategory.Binary or SqlTypeCategory.VarChar or SqlTypeCategory.VarBinary => type.Length is > 0 ? type.Length.Value : 8000,
            SqlTypeCategory.NChar or SqlTypeCategory.NVarChar => type.Length is > 0 ? type.Length.Value * 2 : 8000,
            _ => 0,
        };
        return bytes > 0;
    }
}
