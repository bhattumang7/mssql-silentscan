using System.Buffers.Binary;
using System.Numerics;
using SilentScan.Core.TypeInference;

namespace SilentScan.Core.Optimizer.Engine.Cardinality;

internal sealed class EngineStringSummary
{
    private const int StreamHeaderLength = 0x40;
    private const int CategoryMaskOffset = 0x144;
    private const int MaxNodeCount = 0x10000;
    private const int MaxCharacterBufferLength = 0x44f73;
    private const int MaxPatternLength = 0x50;
    private const int MaxDepth = 2000;
    private const long MaxWork = 50_000_000;
    private const double EmptyMatchCount = 0.1;
    private const int NarrowCharacterSize = 1;
    private const int WideCharacterSize = 2;
    private const ulong SummaryCategoryBit = 2;

    private readonly uint _total;
    private readonly uint _prefixLength;
    private readonly uint _suffixLength;
    private readonly char[] _characters;
    private readonly Node[] _nodes;
    private readonly bool _wide;

    private EngineStringSummary(uint total, uint prefixLength, uint suffixLength, char[] characters, Node[] nodes, bool wide)
    {
        _wide = wide;
        _total = total;
        _prefixLength = prefixLength;
        _suffixLength = suffixLength;
        _characters = characters;
        _nodes = nodes;
    }

    private struct Node
    {
        public uint Text;
        public uint Count;
        public int Child;
        public int Sibling;
    }

    public static bool HasNoSummary(byte[]? stream) =>
        TryReadCategoryMask(stream, out var mask) && (mask & SummaryCategoryBit) == 0;

    private static bool TryReadCategoryMask(byte[]? stream, out ulong mask)
    {
        mask = 0;
        if (stream is null || stream.Length < StreamHeaderLength + CategoryMaskOffset + 16)
        {
            return false;
        }

        var span = stream.AsSpan();
        if (BinaryPrimitives.ReadInt64LittleEndian(span[0x18..]) != stream.Length
            || BinaryPrimitives.ReadInt64LittleEndian(span[0x20..]) != stream.Length - StreamHeaderLength
            || BinaryPrimitives.ReadInt32LittleEndian(span[StreamHeaderLength..]) != 7)
        {
            return false;
        }

        mask = BinaryPrimitives.ReadUInt64LittleEndian(span[(StreamHeaderLength + CategoryMaskOffset)..]);
        return true;
    }

    public static EngineStringSummary? TryParse(byte[]? stream, SqlType? columnType)
    {
        if (!TryReadCategoryMask(stream, out var mask) || (mask & SummaryCategoryBit) == 0)
        {
            return null;
        }

        var span = stream.AsSpan();
        var wide = IsWide(columnType);
        var characterSize = wide ? WideCharacterSize : NarrowCharacterSize;
        var maskOffset = StreamHeaderLength + CategoryMaskOffset;

        var bitCount = BitOperations.PopCount(mask);
        var tableOffset = maskOffset + 8;
        var categoryBase = tableOffset + ((bitCount + 1) * 8L);
        if (categoryBase > stream!.Length)
        {
            return null;
        }

        var entryIndex = BitOperations.PopCount(mask & 3UL) - 1;
        var trieOffset = categoryBase + (long)BinaryPrimitives.ReadUInt64LittleEndian(span[(tableOffset + (entryIndex * 8))..]);
        if (trieOffset < 0 || trieOffset + 5 + 20 > stream.Length || stream[trieOffset] != 0xff)
        {
            return null;
        }

        if (BinaryPrimitives.ReadInt32LittleEndian(span[(int)(trieOffset + 1)..]) != 1)
        {
            return null;
        }

        var position = (int)trieOffset + 5;
        _ = BinaryPrimitives.ReadUInt32LittleEndian(span[position..]);
        var total = BinaryPrimitives.ReadUInt32LittleEndian(span[(position + 4)..]);
        var prefixLength = BinaryPrimitives.ReadUInt32LittleEndian(span[(position + 12)..]);
        var suffixLength = BinaryPrimitives.ReadUInt32LittleEndian(span[(position + 16)..]);
        position += 28;
        if (position + 4 > stream.Length)
        {
            return null;
        }

        var characterLength = BinaryPrimitives.ReadUInt32LittleEndian(span[position..]);
        position += 4;
        if (characterLength > MaxCharacterBufferLength || position + ((long)characterLength * characterSize) + 4 > stream.Length)
        {
            return null;
        }

        var characters = new char[characterLength];
        for (var i = 0; i < characters.Length; i++)
        {
            characters[i] = wide
                ? (char)BinaryPrimitives.ReadUInt16LittleEndian(span[(position + (i * WideCharacterSize))..])
                : (char)stream[position + i];
        }

        position += characters.Length * characterSize;
        var nodeCount = BinaryPrimitives.ReadUInt32LittleEndian(span[position..]);
        position += 4;
        if (nodeCount == 0 || nodeCount > MaxNodeCount)
        {
            return null;
        }

        var nodes = new Node[nodeCount];
        var reader = new NodeReader(stream, position, nodes);
        return reader.Read() ? new EngineStringSummary(total, prefixLength, suffixLength, characters, nodes, wide) : null;
    }

    public static bool UsesSummary(SqlType? type) => type switch
    {
        { Category: SqlTypeCategory.NChar or SqlTypeCategory.NVarChar } => true,
        { Category: SqlTypeCategory.Char or SqlTypeCategory.VarChar } => type.Collation?.Name.EndsWith("_UTF8", StringComparison.OrdinalIgnoreCase) != true,
        _ => false,
    };

    private static bool IsWide(SqlType? type) => type is { Category: SqlTypeCategory.NChar or SqlTypeCategory.NVarChar };

    public static bool IsSupportedColumn(SqlType? type, out int sortId)
    {
        sortId = 0;
        if (!UsesSummary(type) || EngineSqlSortOrder.SortKeyIdOf(type!.Collation) is not { } id)
        {
            return false;
        }

        if (id != EngineSqlSortOrder.BinarySortId && (IsWide(type) || !EngineSqlSortOrder.TryGet(id, out _)))
        {
            return false;
        }

        sortId = id;
        return true;
    }

    public bool TryProbability(string pattern, bool negated, int sortId, out double probability) =>
        TryProbability([(pattern, negated)], true, sortId, out probability);

    public bool TryProbability(IReadOnlyList<(string Pattern, bool Negated)> terms, bool isAnd, int sortId, out double probability)
    {
        probability = 0.0;
        EngineSqlSortOrder? order = null;
        if (sortId != EngineSqlSortOrder.BinarySortId && (_wide || !EngineSqlSortOrder.TryGet(sortId, out order)))
        {
            throw new UnmodeledEstimateException("The sort weights the string summary is matched with are not available for this column's collation.");
        }

        bool[]? combined = null;
        foreach (var (pattern, negated) in terms)
        {
            if (pattern.Length == 0 || !EngineSqlSortOrder.TryRawBytes(pattern, false, out _))
            {
                throw new UnmodeledEstimateException("A LIKE pattern with a non-ASCII character is ordered through the collation's secondary weights, which is not modelled.");
            }

            var matcher = new Matcher(this, order, pattern.ToCharArray());
            bool[] bits;
            try
            {
                if (!matcher.TryFilter(out bits))
                {
                    return false;
                }
            }
            catch (IndexOutOfRangeException)
            {
                throw new UnmodeledEstimateException("The string summary could not be walked for this pattern.");
            }

            if (negated)
            {
                for (var i = 0; i < bits.Length; i++)
                {
                    bits[i] = !bits[i];
                }
            }

            if (combined is null)
            {
                combined = bits;
                continue;
            }

            for (var i = 0; i < combined.Length; i++)
            {
                combined[i] = isAnd ? combined[i] && bits[i] : combined[i] || bits[i];
            }
        }

        if (combined is null)
        {
            return false;
        }

        double count = 0;
        for (var i = 0; i < _nodes.Length; i++)
        {
            if (combined[i])
            {
                count += _nodes[i].Count;
            }
        }

        probability = (count > 0 ? count : EmptyMatchCount) / _total;
        return true;
    }

    private sealed class NodeReader(byte[] stream, int start, Node[] nodes)
    {
        private int _position = start;
        private int _next;

        public bool Read()
        {
            try
            {
                Expand(0, 0);
                return true;
            }
            catch (InvalidDataException)
            {
                return false;
            }
        }

        private byte Expand(int index, int depth)
        {
            if (depth > MaxDepth || index >= nodes.Length || _position + 5 > stream.Length)
            {
                throw new InvalidDataException();
            }

            var flag = stream[_position];
            nodes[index].Text = BinaryPrimitives.ReadUInt32LittleEndian(stream.AsSpan(_position + 1));
            var cursor = _position + 5;
            uint count;
            if ((flag & 0x20) != 0)
            {
                if (cursor + 4 > stream.Length)
                {
                    throw new InvalidDataException();
                }

                count = BinaryPrimitives.ReadUInt32LittleEndian(stream.AsSpan(cursor));
                cursor += 4;
            }
            else if ((flag & 0x10) != 0)
            {
                if (cursor + 1 > stream.Length)
                {
                    throw new InvalidDataException();
                }

                count = stream[cursor];
                cursor += 1;
            }
            else
            {
                count = (uint)(flag & 0xf);
            }

            nodes[index].Count = count;
            _position = cursor;
            if ((flag & 0x40) != 0)
            {
                _next++;
                var current = _next;
                nodes[index].Child = current;
                var childFlag = Expand(current, depth + 1);
                while ((childFlag & 0x80) != 0)
                {
                    _next++;
                    var sibling = _next;
                    nodes[current].Sibling = sibling;
                    current = sibling;
                    childFlag = Expand(current, depth + 1);
                }
            }

            return flag;
        }
    }

    internal static int ElementLength(char[] pattern, int index)
    {
        if (pattern[index] != '[')
        {
            return 1;
        }

        for (var end = index + 1; end < pattern.Length; end++)
        {
            if (pattern[end] == ']')
            {
                return end - index + 1;
            }
        }

        return 1;
    }

    private sealed class Matcher(EngineStringSummary summary, EngineSqlSortOrder? order, char[] rawPattern)
    {
        private bool[] _bits = new bool[summary._nodes.Length];
        private long _work;

        public bool TryFilter(out bool[] bits)
        {
            bits = _bits;
            var minimumLength = 0u;
            var longestRun = 0u;
            var run = 0u;
            for (var index = 0; index < rawPattern.Length; index += ElementLength(rawPattern, index))
            {
                if (rawPattern[index] == '%')
                {
                    run = 0;
                    continue;
                }

                minimumLength++;
                run++;
                longestRun = Math.Max(longestRun, run);
            }

            if (minimumLength > (ulong)summary._prefixLength + summary._suffixLength
                || longestRun > summary._prefixLength
                || longestRun > summary._suffixLength
                || summary._total == 0)
            {
                return false;
            }

            var pattern = new List<char>(rawPattern.Length);
            var previousWasPercent = false;
            foreach (var current in rawPattern)
            {
                if (current == '%')
                {
                    if (!previousWasPercent)
                    {
                        if (pattern.Count == MaxPatternLength)
                        {
                            return false;
                        }

                        pattern.Add(current);
                    }

                    previousWasPercent = true;
                }
                else
                {
                    if (pattern.Count == MaxPatternLength)
                    {
                        return false;
                    }

                    pattern.Add(current);
                    previousWasPercent = false;
                }
            }

            ConsumeChildren(0, pattern.ToArray(), 0, pattern.Count, 0);
            return true;
        }

        private void ConsumeChildren(int node, char[] pattern, int patternStart, int patternLength, int depth)
        {
            if (depth > MaxDepth || ++_work > MaxWork)
            {
                throw new UnmodeledEstimateException("The string summary match exceeded the modelled work bound.");
            }

            var child = summary._nodes[node].Child;
            while (child != 0)
            {
                var text = summary._nodes[child].Text;
                var offset = (int)(text >> 8);
                var length = (int)(text & 0xff);
                if (offset + length > summary._characters.Length)
                {
                    throw new UnmodeledEstimateException("The string summary node text lies outside its character buffer.");
                }

                ConsumeNodeString(child, pattern, patternStart, patternLength, offset, length, depth + 1);
                child = summary._nodes[child].Sibling;
            }
        }

        private int Compare(char left, char right)
        {
            if (!summary._wide && (left >= 0x80 || right >= 0x80))
            {
                throw new UnmodeledEstimateException("A non-ASCII character in a LIKE pattern or string summary is ordered through the collation's secondary weights, which is not modelled.");
            }

            var comparison = order is null ? left.CompareTo(right) : order.CompareStrings([(byte)left], [(byte)right]);
            return comparison == 0 ? 2 : comparison < 0 ? 1 : 4;
        }

        private void ConsumeNodeString(int node, char[] pattern, int patternIndex, int patternLength, int textIndex, int textLength, int depth)
        {
            if (depth > MaxDepth || ++_work > MaxWork)
            {
                throw new UnmodeledEstimateException("The string summary match exceeded the modelled work bound.");
            }

            var characters = summary._characters;
            var first = pattern[patternIndex];
            var lastAdvance = patternIndex;
            while (textLength != 0 && patternLength != 0)
            {
                var current = pattern[patternIndex];
                bool matched;
                if (current == '[')
                {
                    matched = false;
                    var negated = false;
                    var consumed = 1;
                    var cursor = patternIndex + 1;
                    if (1 < patternLength)
                    {
                        var forceMatch = false;
                        if (pattern[cursor] == '^')
                        {
                            cursor = patternIndex + 2;
                            negated = true;
                            consumed = 2;
                            if (patternLength < 3)
                            {
                                forceMatch = true;
                            }
                        }

                        if (forceMatch)
                        {
                            matched = true;
                        }
                        else
                        {
                            var limit = consumed + 2;
                            do
                            {
                                if (limit < patternLength && pattern[cursor + 1] == '-' && pattern[cursor + 2] != ']')
                                {
                                    var low = Compare(pattern[cursor], characters[textIndex]);
                                    var high = Compare(characters[textIndex], pattern[cursor + 2]);
                                    matched = (low & 3) != 0 && (high & 3) != 0;
                                    cursor += 3;
                                    consumed += 3;
                                    limit += 3;
                                }
                                else
                                {
                                    matched = Compare(pattern[cursor], characters[textIndex]) == 2;
                                    cursor += 1;
                                    consumed += 1;
                                    limit += 1;
                                }
                            }
                            while (consumed < patternLength && pattern[cursor] != ']' && !matched);

                            if (negated)
                            {
                                matched = !matched;
                            }
                        }
                    }
                }
                else if (current is '_' or '%')
                {
                    matched = true;
                }
                else
                {
                    matched = Compare(current, characters[textIndex]) == 2;
                }

                if (!matched)
                {
                    break;
                }

                if (first == '%')
                {
                    break;
                }

                var advance = 1;
                if (pattern[patternIndex] == '[')
                {
                    var probe = patternIndex;
                    for (var i = 1; i < patternLength; i++)
                    {
                        if (pattern[probe + 1] == ']')
                        {
                            patternIndex = probe + 2;
                            advance = i + 1;
                            lastAdvance = patternIndex;
                            break;
                        }

                        probe++;
                    }
                }
                else
                {
                    patternIndex++;
                    lastAdvance = patternIndex;
                }

                patternLength -= advance;
                textIndex++;
                textLength--;
                if (patternLength != 0)
                {
                    first = pattern[patternIndex];
                }
            }

            if (first == '%')
            {
                if (patternLength == 1)
                {
                    _bits[node] = true;
                }
                else
                {
                    var continuation = patternIndex;
                    if (pattern[patternIndex] == '[')
                    {
                        var probe = patternIndex + 1;
                        for (var i = 1; i < patternLength; i++)
                        {
                            if (pattern[probe] == ']')
                            {
                                continuation = probe + 1;
                                break;
                            }

                            probe++;
                        }

                        if (patternLength == 0)
                        {
                            continuation = patternIndex + 1;
                        }
                    }
                    else if (patternLength != 0)
                    {
                        continuation = patternIndex + 1;
                    }

                    for (; textLength != 0; textLength--)
                    {
                        ConsumeNodeString(node, pattern, continuation, patternLength - 1, textIndex, textLength, depth + 1);
                        textIndex++;
                        patternIndex = lastAdvance;
                    }
                }
            }
            else
            {
                if (textLength != 0)
                {
                    return;
                }

                if (patternLength == 0)
                {
                    _bits[node] = true;
                    return;
                }
            }

            ConsumeChildren(node, pattern, patternIndex, patternLength, depth + 1);
        }
    }
}
