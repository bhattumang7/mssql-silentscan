using System.Buffers.Binary;
using System.Runtime.InteropServices;

namespace SilentScan.Core.Optimizer.Engine.Cardinality;

internal static class LikeRangeBounds
{
    private const byte BinaryLowPad = 0xff;
    private const byte SortOrderLowPad = 0xfe;

    public readonly record struct Bounds(byte[]? Low, byte[]? High);

    private const int ClassMemberWidth = 0x10;

    private readonly record struct Element(char Character, bool Escaped, int Position);

    public readonly record struct WideBounds(string? Low, string? High);

    public static WideBounds ComputeWide(string pattern, char? escape, int sortId)
    {
        var prefix = new string(LiteralPrefix(pattern, escape, out var setStart));
        if (setStart >= 0
            && pattern.Length > setStart + 2
            && TryWideSetMembers(pattern, escape, setStart, sortId, prefix.Length > 0, out var smallest, out var largest))
        {
            var first = WideRange(prefix + smallest, pattern.Length, sortId);
            var second = WideRange(prefix + largest, pattern.Length, sortId);
            return new WideBounds(
                first.Low is null || second.Low is null ? null : first.Low,
                first.High is null || second.High is null ? null : LargerWide(first.High, second.High, sortId));
        }

        return prefix.Length > 0 ? WideRange(prefix, pattern.Length, sortId) : default;
    }

    private static WideBounds WideRange(string prefix, int length, int sortId) =>
        sortId == EngineSqlSortOrder.WideBinary2SortId
            ? new WideBounds(Binary2Low(prefix, length), Binary2High(prefix))
            : new WideBounds(prefix, WideBinaryHigh(prefix));

    private static int CompareWide(string left, string right, int sortId) =>
        sortId == EngineSqlSortOrder.WideBinary2SortId
            ? EngineSqlSortOrder.CompareWideBinary2(left, right)
            : EngineSqlSortOrder.CompareWideBinary(left, right);

    private static string LargerWide(string first, string second, int sortId) =>
        CompareWide(first, second, sortId) > 0 ? first : second;

    private static string? Binary2Low(string prefix, int length)
    {
        var low = prefix.PadRight(length, char.MaxValue).ToCharArray();
        for (var i = prefix.Length - 1; i >= 0; i--)
        {
            if (low[i] != char.MinValue)
            {
                low[i]--;
                return new string(low);
            }
        }

        return null;
    }

    private static string? Binary2High(string prefix)
    {
        for (var i = prefix.Length - 1; i >= 0; i--)
        {
            if (prefix[i] != char.MaxValue)
            {
                return prefix[..i] + (char)(prefix[i] + 1);
            }
        }

        return null;
    }

    private static string? WideBinaryHigh(string prefix)
    {
        var bytes = new byte[prefix.Length * sizeof(char)];
        MemoryMarshal.AsBytes(prefix.AsSpan()).CopyTo(bytes);
        var length = bytes.Length;
        while (length > sizeof(char))
        {
            if (bytes[length - 1] == byte.MaxValue)
            {
                length--;
                continue;
            }

            bytes[length - 1]++;
            if (length % sizeof(char) != 0)
            {
                bytes[length] = 0;
                length++;
                if (bytes[length - 2] == ' ' && bytes[length - 1] == 0)
                {
                    bytes[length - 2]++;
                }
            }

            return new string(MemoryMarshal.Cast<byte, char>(bytes.AsSpan(0, length)));
        }

        if (prefix[0] == char.MaxValue)
        {
            return null;
        }

        var next = (char)(prefix[0] + 1);
        return (next == ' ' ? (char)(next + 1) : next).ToString();
    }

    private static int CompareMember(char left, char right, int sortId, bool hasPrefix) =>
        sortId == EngineSqlSortOrder.WideBinarySortId && hasPrefix
            ? BinaryPrimitives.ReverseEndianness((ushort)left).CompareTo(BinaryPrimitives.ReverseEndianness((ushort)right))
            : CompareWide(left.ToString(), right.ToString(), sortId);

    private static bool TryWideSetMembers(
        string pattern,
        char? escape,
        int setStart,
        int sortId,
        bool hasPrefix,
        out char smallest,
        out char largest)
    {
        smallest = char.MinValue;
        largest = char.MinValue;
        if (!TryElement(pattern, escape, setStart + 1, out var element, out var next) || element.Character == '^')
        {
            return false;
        }

        smallest = element.Character;
        largest = element.Character;
        var count = 1;
        while (TryElement(pattern, escape, next, out element, out next))
        {
            if (!element.Escaped && element.Character == ']')
            {
                return true;
            }

            count++;
            if (!element.Escaped
                && element.Character == '-'
                && count > 1
                && element.Position + 1 < pattern.Length
                && TryElement(pattern, escape, next, out var end, out _)
                && (end.Escaped || end.Character != ']'))
            {
                count = -1;
                continue;
            }

            if (CompareMember(element.Character, smallest, sortId, hasPrefix) < 0)
            {
                smallest = element.Character;
            }

            if (CompareMember(element.Character, largest, sortId, hasPrefix) > 0)
            {
                largest = element.Character;
            }
        }

        return false;
    }

    public static bool TryCompute(string pattern, char? escape, int sortId, out Bounds bounds)
    {
        bounds = default;
        EngineSqlSortOrder? order = null;
        if (pattern.Any(static character => !char.IsAscii(character))
            || (sortId != EngineSqlSortOrder.BinarySortId && !EngineSqlSortOrder.TryGet(sortId, out order)))
        {
            return false;
        }

        var prefix = Array.ConvertAll(LiteralPrefix(pattern, escape, out var setStart), static character => (byte)character);
        if (setStart >= 0 && pattern.Length > setStart + 3 && TrySetMembers(pattern, escape, setStart, sortId, order, out var smallest, out var largest))
        {
            var first = Range(order, [.. prefix, smallest], pattern.Length);
            var second = Range(order, [.. prefix, largest], pattern.Length);
            bounds = new Bounds(
                first.Low is null || second.Low is null ? null : first.Low,
                first.High is null || second.High is null ? null : Larger(first.High, second.High, sortId, order));
            return true;
        }

        if (prefix.Length > 0)
        {
            bounds = Range(order, prefix, pattern.Length);
        }

        return true;
    }

    private static Bounds Range(EngineSqlSortOrder? order, byte[] prefix, int length) =>
        order is null
            ? new Bounds(BinaryLow(prefix, length), BinaryHigh(prefix, length))
            : new Bounds(SortOrderLow(order, prefix, length), SortOrderHigh(order, prefix));

    private static int Compare(byte[] left, byte[] right, int sortId, EngineSqlSortOrder? order) =>
        order is null || sortId == EngineSqlSortOrder.BinarySortId
            ? EngineSqlSortOrder.CompareBinary(left, right)
            : order.CompareStrings(left, right);

    private static byte[] Larger(byte[] first, byte[] second, int sortId, EngineSqlSortOrder? order) =>
        Compare(first, second, sortId, order) >= 0 ? first : second;

    private static char[] LiteralPrefix(string pattern, char? escape, out int setStart)
    {
        var literal = new List<char>(pattern.Length);
        setStart = -1;
        var position = 0;
        while (TryElement(pattern, escape, position, out var element, out var next))
        {
            if (!element.Escaped && element.Character is '%' or '_')
            {
                break;
            }

            if (!element.Escaped && element.Character == '[')
            {
                if (!TryElement(pattern, escape, next, out var member, out var afterMember)
                    || !TryElement(pattern, escape, afterMember, out var closing, out var afterSet)
                    || closing.Escaped
                    || closing.Character != ']')
                {
                    setStart = element.Position;
                    break;
                }

                literal.Add(member.Character);
                position = afterSet;
                continue;
            }

            literal.Add(element.Character);
            position = next;
        }

        return [.. literal];
    }

    private static bool TryElement(string pattern, char? escape, int position, out Element element, out int next)
    {
        element = default;
        next = position;
        if (position >= pattern.Length)
        {
            return false;
        }

        var escaped = pattern[position] == escape;
        var index = escaped ? position + 1 : position;
        if (index >= pattern.Length)
        {
            return false;
        }

        element = new Element(pattern[index], escaped, index);
        next = index + 1;
        return true;
    }

    private static bool TrySetMembers(
        string pattern,
        char? escape,
        int setStart,
        int sortId,
        EngineSqlSortOrder? order,
        out byte smallest,
        out byte largest)
    {
        smallest = 0;
        largest = 0;
        if (!TryElement(pattern, escape, setStart + 1, out var element, out var next)
            || (!element.Escaped && element.Character == '^'))
        {
            return false;
        }

        smallest = (byte)element.Character;
        largest = smallest;
        var (low, high) = Range(order, [smallest], ClassMemberWidth);
        var count = 0;
        while (element.Escaped || element.Character != ']')
        {
            count++;
            if (!element.Escaped
                && element.Character == '-'
                && count > 1
                && element.Position + 1 < pattern.Length
                && TryElement(pattern, escape, next, out var end, out var afterEnd)
                && (end.Escaped || end.Character != ']'))
            {
                element = end;
                next = afterEnd;
                count = -1;
                continue;
            }

            var member = Range(order, [(byte)element.Character], ClassMemberWidth);
            if (low is not null && member.Low is not null && Compare(member.Low, low, sortId, order) < 0)
            {
                low = member.Low;
                smallest = (byte)element.Character;
            }

            if (high is not null && member.High is not null && Compare(member.High, high, sortId, order) > 0)
            {
                high = member.High;
                largest = (byte)element.Character;
            }

            low = member.Low is null ? null : low;
            high = member.High is null ? null : high;
            if ((low is null && high is null) || !TryElement(pattern, escape, next, out element, out next))
            {
                return false;
            }
        }

        return true;
    }

    private static byte[] Padded(byte[] prefix, int length, byte pad)
    {
        var result = new byte[length];
        Array.Fill(result, pad);
        prefix.CopyTo(result, 0);
        return result;
    }

    private static byte[]? BinaryLow(byte[] prefix, int length)
    {
        var low = Padded(prefix, length, BinaryLowPad);
        for (var i = prefix.Length - 1; i >= 0; i--)
        {
            if (low[i] != 0)
            {
                low[i]--;
                return low;
            }
        }

        return null;
    }

    private static byte[]? BinaryHigh(byte[] prefix, int length)
    {
        var high = Padded(prefix, length, 0);
        for (var i = prefix.Length - 1; i >= 0; i--)
        {
            if (high[i] != 0xff)
            {
                high[i]++;
                return high;
            }
        }

        return null;
    }

    private static byte[]? SortOrderLow(EngineSqlSortOrder order, byte[] prefix, int length)
    {
        for (var count = prefix.Length; count > 0; count--)
        {
            if (order.TryPreviousCharacter(prefix[count - 1], out var previous))
            {
                var low = Padded(prefix[..count], length, SortOrderLowPad);
                low[count - 1] = previous;
                return low;
            }
        }

        return null;
    }

    private static byte[]? SortOrderHigh(EngineSqlSortOrder order, byte[] prefix)
    {
        for (var count = prefix.Length; count > 0; count--)
        {
            if (order.TryNextCharacter(prefix[count - 1], out var next))
            {
                var high = prefix[..count];
                high[count - 1] = next;
                return high;
            }
        }

        return null;
    }
}
