using SilentScan.Core.Optimizer.Ir;

namespace SilentScan.Core.Optimizer.Engine.Cardinality;

internal static class WindowsSortCompare
{
    private const int Version80 = 80;
    private const int Version100 = 100;

    private const int LocaleMask = 0x7f;
    private const int UnitedStatesEnglishLocale = 8;
    private const int VersionShift = 17;
    private const int VersionMask = 0x7f;
    private const int IgnoreCaseFlag = 0x1000;
    private const int IgnoreAccentFlag = 0x2000;
    private const int IgnoreKanaFlag = 0x4000;
    private const int IgnoreWidthFlag = 0x8000;
    private const int UnmodelledFlags = 0x10000 | 0x800 | 0x200;

    private const int LastSpecialMember80 = 0x0b;
    private const int CaseBits80 = 0x3f;
    private const uint IgnoreCaseMask = 0xe7ffffff;
    private const uint IgnoreAccentMask = 0xff00ffff;
    private const uint IgnoreKanaMask = 0xdfffffff;
    private const uint IgnoreWidthMask = 0xfeffffff;

    private const int Ignorable = 0;
    private const int NonspaceMark = 1;
    private const int Expansion = 2;
    private const int FarEast = 3;
    private const int Jamo = 4;
    private const int Extension = 5;
    private const int Punctuation = 6;
    private const int LastSymbolOrLatin = 0x14;

    private const int DiacriticLevel = 0;
    private const int CaseLevel = 1;
    private const int PunctuationLevel = 6;
    private const int NoDifference = 7;

    private const byte CaseBits = 0x18;
    private const byte KanaBit = 0x20;
    private const byte WidthBit = 0x01;

    public readonly record struct Options(bool IgnoreCase, bool IgnoreNonSpace, bool IgnoreKana, bool IgnoreWidth, int Version);

    public static bool TryOptions(string collationName, out Options options)
    {
        options = default;
        if (!CollationWords.TryGet(collationName, out var word))
        {
            return false;
        }

        var version = ((word >> VersionShift) & VersionMask) switch
        {
            0 => Version80,
            2 => Version100,
            _ => 0,
        };
        if (version == 0 || (word & LocaleMask) != UnitedStatesEnglishLocale || (word & UnmodelledFlags) != 0)
        {
            return false;
        }

        options = new Options(
            (word & IgnoreCaseFlag) != 0,
            (word & IgnoreAccentFlag) != 0,
            (word & IgnoreKanaFlag) != 0,
            (word & IgnoreWidthFlag) != 0,
            version);
        return true;
    }

    public static bool TryCompare(WindowsSortWeights weights, Options options, string left, string right, out int sign)
    {
        if (options.Version == Version80)
        {
            return TryCompare80(weights, options, left, right, out sign);
        }

        sign = 0;
        var caseMask = byte.MaxValue;
        caseMask &= options.IgnoreCase ? unchecked((byte)~CaseBits) : byte.MaxValue;
        caseMask &= options.IgnoreKana ? unchecked((byte)~KanaBit) : byte.MaxValue;
        caseMask &= options.IgnoreWidth ? unchecked((byte)~WidthBit) : byte.MaxValue;

        var first = new Cursor(left);
        var second = new Cursor(right);
        var levels = new LevelRecord();
        var afterSymbolOrLatin = true;
        while (!first.Done || !second.Done)
        {
            first.PadWhenDone();
            second.PadWhenDone();
            var a = new Weight(weights[first.Current]);
            var b = new Weight(weights[second.Current]);
            if (a.Member <= Punctuation || b.Member <= Punctuation)
            {
                var skipMarks = options.IgnoreNonSpace && afterSymbolOrLatin;
                var skipFirst = a.Member == Ignorable || (skipMarks && a.Member == NonspaceMark);
                var skipSecond = b.Member == Ignorable || (skipMarks && b.Member == NonspaceMark);
                if (skipFirst)
                {
                    first.Advance();
                }

                if (skipSecond)
                {
                    second.Advance();
                }

                if (a.Member == Expansion || b.Member == Expansion)
                {
                    return false;
                }

                if (skipFirst || skipSecond)
                {
                    continue;
                }

                if (a.Member is FarEast or Jamo or Extension || b.Member is FarEast or Jamo or Extension)
                {
                    return false;
                }

                if (TryConsumeSpecial(weights, ref first, ref second, a, b, ref levels))
                {
                    continue;
                }
            }

            if (a.Member != b.Member || a.Alphabetic != b.Alphabetic)
            {
                sign = (a.Member, a.Alphabetic).CompareTo((b.Member, b.Alphabetic)) < 0 ? -1 : 1;
                return true;
            }

            var symbolOrLatin = a.Member <= LastSymbolOrLatin;
            afterSymbolOrLatin = symbolOrLatin;
            if (a.Entry != b.Entry)
            {
                if (!(options.IgnoreNonSpace && symbolOrLatin) && levels.Level > DiacriticLevel)
                {
                    var firstSum = (a.Diacritic + first.TrailingDiacritics(weights, passIgnorable: true)) & ushort.MaxValue;
                    var secondSum = (b.Diacritic + second.TrailingDiacritics(weights, passIgnorable: true)) & ushort.MaxValue;
                    if (firstSum != secondSum)
                    {
                        levels.Set(DiacriticLevel, firstSum < secondSum ? -1 : 1);
                    }
                }

                if (!(options.IgnoreWidth && options.IgnoreCase && symbolOrLatin) && levels.Level > CaseLevel)
                {
                    var mask = symbolOrLatin ? caseMask : (byte)(caseMask | CaseBits);
                    var firstCase = a.Case & mask;
                    var secondCase = b.Case & mask;
                    if (firstCase != secondCase)
                    {
                        levels.Set(CaseLevel, firstCase < secondCase ? -1 : 1);
                    }
                }
            }

            first.Advance();
            second.Advance();
        }

        sign = levels.Level == NoDifference ? 0 : levels.Sign;
        return true;
    }

    private static bool TryConsumeSpecial(
        WindowsSortWeights weights,
        ref Cursor first,
        ref Cursor second,
        Weight a,
        Weight b,
        ref LevelRecord levels)
    {
        if (a.Member == Punctuation && b.Member == Punctuation)
        {
            return TryConsumePunctuationPair(ref first, ref second, a, b, byte.MaxValue, ref levels);
        }

        var consumed = false;
        if (a.Member == NonspaceMark)
        {
            var firstSum = (a.Diacritic + first.TrailingDiacritics(weights, passIgnorable: true)) & ushort.MaxValue;
            var secondSum = 0;
            if (b.Member == NonspaceMark)
            {
                secondSum = (b.Diacritic + second.TrailingDiacritics(weights, passIgnorable: true)) & ushort.MaxValue;
                second.Advance();
            }

            if (firstSum != secondSum && levels.Level > DiacriticLevel)
            {
                levels.Set(DiacriticLevel, secondSum < firstSum ? 1 : -1);
            }

            first.Advance();
            consumed = true;
        }
        else if (a.Member == Punctuation)
        {
            levels.PunctuationOnFirst();
            first.Advance();
            consumed = true;
        }

        if (b.Member == NonspaceMark && a.Member != NonspaceMark)
        {
            var secondSum = (b.Diacritic + second.TrailingDiacritics(weights, passIgnorable: true)) & ushort.MaxValue;
            if (levels.Level > DiacriticLevel && secondSum != 0)
            {
                levels.Set(DiacriticLevel, -1);
            }

            second.Advance();
            consumed = true;
        }
        else if (b.Member == Punctuation)
        {
            levels.PunctuationOnSecond();
            second.Advance();
            consumed = true;
        }

        return consumed;
    }

    private static bool TryConsumePunctuationPair(
        ref Cursor first,
        ref Cursor second,
        Weight a,
        Weight b,
        int caseBits,
        ref LevelRecord levels)
    {
        if (levels.Level >= PunctuationLevel)
        {
            int? difference = null;
            var atLevel = levels.Level == PunctuationLevel;
            if (atLevel && levels.FirstHolds && !levels.SecondHolds)
            {
                difference = -1;
            }
            else if (atLevel && !levels.FirstHolds && levels.SecondHolds)
            {
                difference = 1;
            }
            else if (!(atLevel && levels.FirstHolds && levels.SecondHolds))
            {
                if (a.Alphabetic != b.Alphabetic)
                {
                    difference = a.Alphabetic < b.Alphabetic ? -1 : 1;
                }
                else if ((a.Case & caseBits) != (b.Case & caseBits))
                {
                    difference = (a.Case & caseBits) < (b.Case & caseBits) ? -1 : 1;
                }
                else
                {
                    return false;
                }
            }

            if (difference is { } sign)
            {
                levels.FirstHolds = true;
                levels.SecondHolds = true;
                levels.Set(PunctuationLevel, sign);
            }
        }

        first.Advance();
        second.Advance();
        return true;
    }

    private static bool TryCompare80(WindowsSortWeights weights, Options options, string left, string right, out int sign)
    {
        sign = 0;
        var mask = uint.MaxValue;
        mask &= options.IgnoreCase ? IgnoreCaseMask : uint.MaxValue;
        mask &= options.IgnoreNonSpace ? IgnoreAccentMask : uint.MaxValue;
        mask &= options.IgnoreKana ? IgnoreKanaMask : uint.MaxValue;
        mask &= options.IgnoreWidth ? IgnoreWidthMask : uint.MaxValue;

        var first = new Cursor(left);
        var second = new Cursor(right);
        var levels = new LevelRecord();
        while (!first.Done || !second.Done)
        {
            first.PadWhenDone();
            second.PadWhenDone();
            var a = new Weight(weights[first.Current] & mask);
            var b = new Weight(weights[second.Current] & mask);
            if (a.Member <= LastSpecialMember80 || b.Member <= LastSpecialMember80)
            {
                var skipFirst = a.Member == Ignorable || (options.IgnoreNonSpace && a.Member == NonspaceMark);
                var skipSecond = b.Member == Ignorable || (options.IgnoreNonSpace && b.Member == NonspaceMark);
                if (skipFirst)
                {
                    first.Advance();
                }

                if (skipSecond)
                {
                    second.Advance();
                }

                if (a.Member == Expansion || b.Member == Expansion)
                {
                    return false;
                }

                if (skipFirst || skipSecond || TryConsumeSpecial80(weights, ref first, ref second, a, b, ref levels))
                {
                    continue;
                }

                if (a.Member == FarEast || b.Member == FarEast)
                {
                    return false;
                }
            }

            if (a.Member != b.Member || a.Alphabetic != b.Alphabetic)
            {
                sign = (a.Member, a.Alphabetic).CompareTo((b.Member, b.Alphabetic)) < 0 ? -1 : 1;
                return true;
            }

            if (!options.IgnoreNonSpace && levels.Level > DiacriticLevel)
            {
                var firstSum = (a.Diacritic + first.TrailingDiacritics(weights, passIgnorable: false)) & ushort.MaxValue;
                var secondSum = (b.Diacritic + second.TrailingDiacritics(weights, passIgnorable: false)) & ushort.MaxValue;
                if (firstSum != secondSum)
                {
                    levels.Set(DiacriticLevel, firstSum < secondSum ? -1 : 1);
                }
            }

            if (!(options.IgnoreWidth && options.IgnoreCase) && levels.Level > CaseLevel)
            {
                var firstCase = a.Case & CaseBits80;
                var secondCase = b.Case & CaseBits80;
                if (firstCase != secondCase)
                {
                    levels.Set(CaseLevel, firstCase < secondCase ? -1 : 1);
                }
            }

            first.Advance();
            second.Advance();
        }

        sign = levels.Level == NoDifference ? 0 : levels.Sign;
        return true;
    }

    private static bool TryConsumeSpecial80(
        WindowsSortWeights weights,
        ref Cursor first,
        ref Cursor second,
        Weight a,
        Weight b,
        ref LevelRecord levels)
    {
        if (a.Member == Punctuation && b.Member == Punctuation)
        {
            return TryConsumePunctuationPair(ref first, ref second, a, b, CaseBits80, ref levels);
        }

        var consumed = false;
        if (a.Member == NonspaceMark && b.Member != NonspaceMark)
        {
            if (levels.Level > DiacriticLevel)
            {
                levels.Set(DiacriticLevel, 1);
            }

            first.TrailingDiacritics(weights, passIgnorable: false);
            first.Advance();
            consumed = true;
        }
        else if (a.Member == Punctuation)
        {
            levels.PunctuationOnFirst();
            first.Advance();
            consumed = true;
        }

        if (b.Member == NonspaceMark && a.Member != NonspaceMark)
        {
            if (levels.Level > DiacriticLevel)
            {
                levels.Set(DiacriticLevel, -1);
            }

            second.TrailingDiacritics(weights, passIgnorable: false);
            second.Advance();
            consumed = true;
        }
        else if (b.Member == Punctuation)
        {
            levels.PunctuationOnSecond();
            second.Advance();
            consumed = true;
        }

        return consumed;
    }

    private readonly record struct Weight(uint Entry)
    {
        public int Alphabetic => (byte)Entry;

        public int Member => (byte)(Entry >> 8);

        public int Diacritic => (byte)(Entry >> 16);

        public int Case => (byte)(Entry >> 24);
    }

    private struct LevelRecord
    {
        public LevelRecord()
        {
        }

        public int Level { get; private set; } = NoDifference;

        public int Sign { get; private set; }

        public bool FirstHolds { get; set; } = true;

        public bool SecondHolds { get; set; } = true;

        public void Set(int level, int sign)
        {
            Level = level;
            Sign = sign;
        }

        public void PunctuationOnFirst()
        {
            if (Level > PunctuationLevel || (Level == PunctuationLevel && !FirstHolds))
            {
                SecondHolds &= Level == PunctuationLevel;
                FirstHolds = true;
                Set(PunctuationLevel, 1);
            }
        }

        public void PunctuationOnSecond()
        {
            if (Level > PunctuationLevel || (Level == PunctuationLevel && !SecondHolds))
            {
                FirstHolds &= Level == PunctuationLevel;
                SecondHolds = true;
                Set(PunctuationLevel, -1);
            }
        }
    }

    private struct Cursor(string text)
    {
        private string _text = text;
        private int _position;

        public readonly bool Done => _position >= _text.Length;

        public readonly char Current => _text[_position];

        public void Advance() => _position++;

        public void PadWhenDone()
        {
            if (Done)
            {
                _text = " ";
                _position = 0;
            }
        }

        public int TrailingDiacritics(WindowsSortWeights weights, bool passIgnorable)
        {
            var sum = 0;
            while (_position + 1 < _text.Length)
            {
                var next = new Weight(weights[_text[_position + 1]]);
                if (next.Member == NonspaceMark)
                {
                    sum = (sum + next.Diacritic) & ushort.MaxValue;
                }
                else if (!passIgnorable || next.Member != Ignorable)
                {
                    break;
                }

                _position++;
            }

            return sum;
        }
    }
}
