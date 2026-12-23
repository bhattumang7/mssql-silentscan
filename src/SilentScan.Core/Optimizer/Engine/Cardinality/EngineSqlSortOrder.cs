using System.Buffers.Binary;
using System.Text.Json;
using SilentScan.Core.TypeInference;

namespace SilentScan.Core.Optimizer.Engine.Cardinality;

internal sealed class EngineSqlSortOrder
{
    private const int KeyCapacity = 0xff;
    private const int SpaceCode = 0x20;
    private const int MaxVarcharBytes = 0x20;
    public const int MaxComparedBytes = 0x40;
    public const int BinarySortId = -1;

    private static readonly Dictionary<int, EngineSqlSortOrder> Orders = LoadEmbedded();

    private readonly byte[] _direct;
    private readonly byte[] _smel;

    private EngineSqlSortOrder(byte[] direct, byte[] smel)
    {
        _direct = direct;
        _smel = smel;
    }

    public enum InterpolationOutcome
    {
        Unsupported,
        Declined,
        Interpolated,
    }

    public static int? SortIdOf(Collation? collation)
    {
        if (collation is null)
        {
            return null;
        }

        var sortId = collation.Name.ToUpperInvariant() switch
        {
            "SQL_LATIN1_GENERAL_CP1_CS_AS" => 51,
            "SQL_LATIN1_GENERAL_CP1_CI_AS" => 52,
            "SQL_LATIN1_GENERAL_PREF_CP1_CI_AS" => 53,
            "SQL_LATIN1_GENERAL_CP1_CI_AI" => 54,
            _ => 0,
        };
        return sortId != 0 && Orders.ContainsKey(sortId) ? sortId : null;
    }

    public static int? SortKeyIdOf(Collation? collation)
    {
        if (collation is not null && collation.Name.Contains("_BIN", StringComparison.OrdinalIgnoreCase))
        {
            return BinarySortId;
        }

        return SortIdOf(collation);
    }

    public static bool IsCaseInsensitiveOrder(int sortId) => sortId is 52 or 53 or 54;

    public static bool IsModelledKeyOrder(int sortId) => sortId == BinarySortId || sortId == 51 || IsCaseInsensitiveOrder(sortId);

    public static int CompareBinary(byte[] left, byte[] right)
    {
        var length = Math.Max(left.Length, right.Length);
        for (var i = 0; i < length; i++)
        {
            var l = i < left.Length ? left[i] : SpaceCode;
            var r = i < right.Length ? right[i] : SpaceCode;
            if (l != r)
            {
                return l < r ? -1 : 1;
            }
        }

        return 0;
    }

    public static InterpolationOutcome InterpolateBinary(byte[] low, byte[] value, byte[] high, out double fraction)
    {
        fraction = 0.0;
        var minRaw = Math.Min(low.Length, Math.Min(high.Length, value.Length));
        var first = 0;
        while (first < minRaw && low[first] == high[first])
        {
            first++;
        }

        if (first == minRaw)
        {
            return InterpolationOutcome.Declined;
        }

        var limit = minRaw;
        var index = 0;
        while (index < limit)
        {
            if (low[index] != high[index])
            {
                break;
            }

            if (value[index] != low[index])
            {
                return InterpolationOutcome.Declined;
            }

            index++;
        }

        if (index >= limit || low[index] >= high[index])
        {
            return InterpolationOutcome.Declined;
        }

        var accumulatedLow = 0.0;
        var accumulatedHigh = 0.0;
        var accumulatedValue = 0.0;
        var taken = 0;
        for (; index < limit; index++)
        {
            accumulatedLow = accumulatedLow * 256.0 + low[index];
            accumulatedHigh = accumulatedHigh * 256.0 + high[index];
            accumulatedValue = accumulatedValue * 256.0 + value[index];
            taken++;
            if (taken > 7)
            {
                break;
            }
        }

        if (accumulatedValue < accumulatedLow)
        {
            return InterpolationOutcome.Declined;
        }

        if (accumulatedValue <= accumulatedHigh && accumulatedLow != accumulatedHigh)
        {
            var ratio = (accumulatedValue - accumulatedLow) / (accumulatedHigh - accumulatedLow);
            fraction = Math.Max(0.0, Math.Min(ratio, 1.0));
            return InterpolationOutcome.Interpolated;
        }

        return InterpolationOutcome.Declined;
    }

    public static bool EqualityOnStringLiteralIsModelled(SqlType? columnType, string literal)
    {
        if (columnType is null)
        {
            return true;
        }

        if (!EqualityMatchesCaseInsensitiveKeyCompare(columnType.Collation)
            && !(SortKeyIdOf(columnType.Collation) is BinarySortId or 51 && columnType.Category is SqlTypeCategory.Char or SqlTypeCategory.VarChar)
            && !IsWideBinary(columnType, literal))
        {
            return false;
        }

        return columnType.IsMax || columnType.Length is not { } length || literal.TrimEnd(' ').Length <= length;
    }

    public static int CompareStrings(SqlType? columnType, string left, string right)
    {
        if (columnType is not null && IsWideBinary(columnType, left) && IsWideBinary(columnType, right))
        {
            return columnType.Collation!.Name.Contains("BIN2", StringComparison.OrdinalIgnoreCase)
                ? CompareWideBinary2(left, right)
                : CompareWideBinary(left, right);
        }

        if (columnType is not null
            && columnType.Category is SqlTypeCategory.Char or SqlTypeCategory.VarChar
            && SortKeyIdOf(columnType.Collation) is { } sortId
            && IsModelledKeyOrder(sortId)
            && TryRawBytes(left, false, out _)
            && TryRawBytes(right, false, out _))
        {
            return new SqlSortString(left, sortId).CompareTo(new SqlSortString(right, sortId));
        }

        throw new UnmodeledEstimateException("Ordering string constants on a column whose collation has no modelled sort order is not modelled.");
    }

    private static bool IsWideBinary(SqlType columnType, string text) =>
        columnType.IsUnicodeString
        && SortKeyIdOf(columnType.Collation) == BinarySortId
        && !text.Any(char.IsSurrogate);

    private static int CompareWideBinary2(string left, string right)
    {
        for (var i = 0; i < Math.Max(left.Length, right.Length); i++)
        {
            var leftUnit = i < left.Length ? left[i] : ' ';
            var rightUnit = i < right.Length ? right[i] : ' ';
            if (leftUnit != rightUnit)
            {
                return leftUnit.CompareTo(rightUnit) < 0 ? -1 : 1;
            }
        }

        return 0;
    }

    private static int CompareWideBinary(string left, string right)
    {
        var trimmedLeft = left.TrimEnd(' ');
        var trimmedRight = right.TrimEnd(' ');
        var shorter = Math.Min(trimmedLeft.Length, trimmedRight.Length);
        for (var i = 0; i < shorter; i++)
        {
            int leftUnit = trimmedLeft[i];
            int rightUnit = trimmedRight[i];
            if (i > 0)
            {
                leftUnit = BinaryPrimitives.ReverseEndianness((ushort)leftUnit);
                rightUnit = BinaryPrimitives.ReverseEndianness((ushort)rightUnit);
            }

            if (leftUnit != rightUnit)
            {
                return Math.Sign(leftUnit - rightUnit);
            }
        }

        return Math.Sign(trimmedLeft.Length - trimmedRight.Length);
    }

    public static bool StringDomainOrderIsModelled(SqlType type, string value)
    {
        if (type.Collation is null)
        {
            return false;
        }

        var name = type.Collation.Name.ToUpperInvariant();
        if (name.Contains("BIN2", StringComparison.Ordinal)
            || (name.Contains("BIN", StringComparison.Ordinal) && !type.IsUnicodeString))
        {
            return value.All(c => c is >= 'a' and <= 'z' or >= '0' and <= '9');
        }

        var latin1 = name.StartsWith("LATIN1_GENERAL_", StringComparison.Ordinal)
            || name.StartsWith("SQL_LATIN1_GENERAL_", StringComparison.Ordinal);
        if (!latin1 || !name.Contains("_CI_", StringComparison.Ordinal) || name.Contains("BIN", StringComparison.Ordinal))
        {
            return false;
        }

        return value.All(char.IsAsciiLetterOrDigit);
    }

    public static bool IsLatin1CaseInsensitiveWindowsCollation(Collation? collation)
    {
        if (collation is null)
        {
            return false;
        }

        var name = collation.Name.ToUpperInvariant();
        return name.StartsWith("LATIN1_GENERAL_CI_", StringComparison.Ordinal);
    }

    public static bool EqualityMatchesCaseInsensitiveKeyCompare(Collation? collation)
    {
        if (collation is null)
        {
            return true;
        }

        var name = collation.Name.ToUpperInvariant();
        return !name.Contains("_CS", StringComparison.Ordinal) && !name.Contains("_BIN", StringComparison.Ordinal);
    }

    public static bool TryGet(int sortId, out EngineSqlSortOrder order) => Orders.TryGetValue(sortId, out order!);

    public static bool TryRawBytes(string text, bool truncateToInterpolationWidth, out byte[] bytes)
    {
        bytes = [];
        foreach (var unit in text)
        {
            if (unit >= 0x80)
            {
                return false;
            }
        }

        var length = truncateToInterpolationWidth ? Math.Min(text.Length, MaxVarcharBytes) : text.Length;
        bytes = new byte[length];
        for (var i = 0; i < length; i++)
        {
            bytes[i] = (byte)text[i];
        }

        return true;
    }

    public int CompareStrings(byte[] left, byte[] right)
    {
        var padded = Math.Max(left.Length, right.Length);
        var leftKey = Normalize(left, padded);
        var rightKey = Normalize(right, padded);
        return leftKey.AsSpan().SequenceCompareTo(rightKey);
    }

    public InterpolationOutcome Interpolate(byte[] low, byte[] value, byte[] high, out double fraction)
    {
        fraction = 0.0;
        var minRaw = Math.Min(low.Length, Math.Min(high.Length, value.Length));
        var first = 0;
        while (first < minRaw && low[first] == high[first])
        {
            first++;
        }

        if (first == minRaw)
        {
            return InterpolationOutcome.Declined;
        }

        var padded = Math.Max(low.Length, Math.Max(high.Length, value.Length));
        var lowKey = Normalize(low, padded);
        var highKey = Normalize(high, padded);
        var valueKey = Normalize(value, padded);
        var limit = Math.Min(lowKey.Length, Math.Min(highKey.Length, valueKey.Length));
        var index = 0;
        while (index < limit)
        {
            if (lowKey[index] != highKey[index])
            {
                break;
            }

            if (valueKey[index] != lowKey[index])
            {
                return InterpolationOutcome.Declined;
            }

            index++;
        }

        if (index >= limit || lowKey[index] >= highKey[index])
        {
            return InterpolationOutcome.Declined;
        }

        var accumulatedLow = 0.0;
        var accumulatedHigh = 0.0;
        var accumulatedValue = 0.0;
        var taken = 0;
        for (; index < limit; index++)
        {
            if (lowKey[index] == highKey[index] && lowKey[index] == 0x0e)
            {
                continue;
            }

            accumulatedLow = accumulatedLow * 256.0 + lowKey[index];
            accumulatedHigh = accumulatedHigh * 256.0 + highKey[index];
            accumulatedValue = accumulatedValue * 256.0 + valueKey[index];
            taken++;
            if (taken > 7)
            {
                break;
            }
        }

        if (accumulatedValue < accumulatedLow)
        {
            return InterpolationOutcome.Declined;
        }

        if (accumulatedValue <= accumulatedHigh && accumulatedLow != accumulatedHigh)
        {
            var ratio = (accumulatedValue - accumulatedLow) / (accumulatedHigh - accumulatedLow);
            fraction = Math.Max(0.0, Math.Min(ratio, 1.0));
            return InterpolationOutcome.Interpolated;
        }

        return InterpolationOutcome.Declined;
    }

    private static Dictionary<int, EngineSqlSortOrder> LoadEmbedded()
    {
        var assembly = typeof(EngineSqlSortOrder).Assembly;
        var resourceName = $"{assembly.GetName().Name}.Optimizer.Engine.Cardinality.SqlSortOrders.json";
        using var stream = assembly.GetManifestResourceStream(resourceName)
            ?? throw new InvalidOperationException($"Embedded resource '{resourceName}' not found - the sort order data is missing from the build.");

        var document = JsonSerializer.Deserialize<Dictionary<string, Dictionary<string, string>>>(stream)
            ?? throw new InvalidOperationException("SqlSortOrders.json deserialized to null.");

        return document.ToDictionary(
            entry => int.Parse(entry.Key, System.Globalization.CultureInfo.InvariantCulture),
            entry => new EngineSqlSortOrder(Convert.FromHexString(entry.Value["direct"]), Convert.FromHexString(entry.Value["smel"])));
    }

    private uint DirectValue(int code) => BitConverter.ToUInt32(_direct, code * 4);

    private bool IsDirect(int code) => _direct[code * 4 + 2] != 0;

    private byte[] Normalize(byte[] bytes, int padded)
    {
        var output = new List<byte>(padded * 2);
        var pad = (byte)(padded - bytes.Length);
        EmitPass(bytes, output, 0);
        output.AddRange(Enumerable.Repeat((byte)DirectValue(SpaceCode), pad));
        EmitPass(bytes, output, 8);
        output.AddRange(Enumerable.Repeat((byte)(DirectValue(SpaceCode) >> 8), pad));
        return output.ToArray();
    }

    private void EmitPass(byte[] bytes, List<byte> output, int shift)
    {
        var start = output.Count;
        var position = 0;
        uint pending = 0;
        while (output.Count - start < KeyCapacity)
        {
            uint produced;
            if (pending == 0)
            {
                if (position >= bytes.Length)
                {
                    break;
                }

                var code = bytes[position++];
                if (IsDirect(code))
                {
                    produced = DirectValue(code);
                }
                else
                {
                    Smel(_direct[code * 4 + 3], bytes, ref position, out produced, out pending);
                }
            }
            else
            {
                produced = pending;
                pending = 0;
            }

            output.Add((byte)(produced >> shift));
        }
    }

    private void Smel(int index, byte[] bytes, ref int position, out uint first, out uint second)
    {
        first = 0;
        second = 0;
        while (index != 0xff)
        {
            var offset = index * 12;
            var kind = _smel[offset + 1];
            if (kind == 0)
            {
                first = BitConverter.ToUInt32(_smel, offset + 4);
                return;
            }

            if (kind == 3)
            {
                first = BitConverter.ToUInt32(_smel, offset + 4);
                second = BitConverter.ToUInt32(_smel, offset + 8);
                return;
            }

            if (kind != 1)
            {
                return;
            }

            if (position < bytes.Length && bytes[position] == _smel[offset + 4])
            {
                position++;
                first = BitConverter.ToUInt32(_smel, offset + 8);
                return;
            }

            index = _smel[offset];
        }
    }
}

internal readonly record struct SqlSortString(string Text, int SortId) : IComparable<SqlSortString>, IComparable
{
    public int CompareTo(SqlSortString other)
    {
        if (SortId == EngineSqlSortOrder.BinarySortId
            && EngineSqlSortOrder.TryRawBytes(Text, false, out var binaryLeft)
            && EngineSqlSortOrder.TryRawBytes(other.Text, false, out var binaryRight))
        {
            return EngineSqlSortOrder.CompareBinary(binaryLeft, binaryRight);
        }

        if (!EngineSqlSortOrder.TryGet(SortId, out var order)
            || !EngineSqlSortOrder.TryRawBytes(Text, false, out var left)
            || !EngineSqlSortOrder.TryRawBytes(other.Text, false, out var right))
        {
            return string.Compare(Text, other.Text, StringComparison.OrdinalIgnoreCase);
        }

        return order.CompareStrings(left, right);
    }

    int IComparable.CompareTo(object? obj) =>
        obj is SqlSortString other ? CompareTo(other) : throw new ArgumentException("Not a sort-order string key.", nameof(obj));
}
