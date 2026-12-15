using SilentScan.Core.TypeInference;

namespace SilentScan.Core.Rules;

public static class FormatStringValidity
{
    private const string IntegerStandardLetters = "cdefgnpx";

    private const string ExactNumericStandardLetters = "cefgnp";

    private const string FloatingStandardLetters = "cefgnpr";

    private const string DateStandardLetters = "dDfFgGmMoOrRsTtuUyY";

    private const string DateTimeOffsetStandardLetters = "dDfFgGmMoOrRsTtuyY";

    private const string TimeStandardLetters = "cgGtT";

    private const string TimeCustomLetters = "hmsfFd";

    private const int MaximumFractionDigits = 7;

    private const int MaximumDayDigits = 8;

    private const int MaximumClockDigits = 2;

    public static bool ReturnsNull(SqlTypeCategory category, string format) => category switch
    {
        SqlTypeCategory.TinyInt or SqlTypeCategory.SmallInt or SqlTypeCategory.Int or SqlTypeCategory.BigInt =>
            NumberStandardLetterRejected(format, IntegerStandardLetters),
        SqlTypeCategory.Decimal or SqlTypeCategory.Money or SqlTypeCategory.SmallMoney =>
            NumberStandardLetterRejected(format, ExactNumericStandardLetters),
        SqlTypeCategory.Float or SqlTypeCategory.Real =>
            NumberStandardLetterRejected(format, FloatingStandardLetters),
        SqlTypeCategory.Date or SqlTypeCategory.DateTime or SqlTypeCategory.SmallDateTime or SqlTypeCategory.DateTime2 =>
            DateFormatRejected(format, DateStandardLetters),
        SqlTypeCategory.DateTimeOffset => DateFormatRejected(format, DateTimeOffsetStandardLetters),
        SqlTypeCategory.Time => TimeFormatRejected(format),
        _ => false,
    };

    public static string? ValidReplacement(SqlTypeCategory category) => category switch
    {
        SqlTypeCategory.TinyInt or SqlTypeCategory.SmallInt or SqlTypeCategory.Int or SqlTypeCategory.BigInt => "D",
        SqlTypeCategory.Decimal or SqlTypeCategory.Money or SqlTypeCategory.SmallMoney or SqlTypeCategory.Float or SqlTypeCategory.Real => "N2",
        SqlTypeCategory.Date or SqlTypeCategory.DateTime or SqlTypeCategory.SmallDateTime or SqlTypeCategory.DateTime2 or SqlTypeCategory.DateTimeOffset => "G",
        SqlTypeCategory.Time => "c",
        _ => null,
    };

    private static bool NumberStandardLetterRejected(string format, string accepted)
    {
        if (format.Length == 0 || !char.IsAsciiLetter(format[0]))
        {
            return false;
        }

        var index = 1;
        if (index < format.Length && char.IsAsciiDigit(format[index]))
        {
            var digits = format[index++] - '0';
            while (index < format.Length && char.IsAsciiDigit(format[index]))
            {
                digits = (digits * 10) + (format[index++] - '0');
                if (digits >= 10)
                {
                    break;
                }
            }
        }

        return index >= format.Length && !accepted.Contains(char.ToLowerInvariant(format[0]), StringComparison.Ordinal);
    }

    private static bool DateFormatRejected(string format, string standardLetters)
    {
        if (format.Length == 0)
        {
            return false;
        }

        if (format.Length == 1)
        {
            return !standardLetters.Contains(format[0], StringComparison.Ordinal);
        }

        var index = 0;
        while (index < format.Length)
        {
            var current = format[index];
            switch (current)
            {
                case '\'' or '"':
                    if (!SkipQuoted(format, ref index))
                    {
                        return true;
                    }

                    break;
                case '\\':
                    if (index + 1 >= format.Length)
                    {
                        return true;
                    }

                    index += 2;
                    break;
                case '%':
                    if (index + 1 >= format.Length || format[index + 1] is '%' or '\'' or '"' or '\\')
                    {
                        return true;
                    }

                    index += 2;
                    break;
                case 'f' or 'F':
                    if (RunLength(format, index) > MaximumFractionDigits)
                    {
                        return true;
                    }

                    index += RunLength(format, index);
                    break;
                default:
                    index++;
                    break;
            }
        }

        return false;
    }

    private static bool TimeFormatRejected(string format)
    {
        if (format.Length == 0)
        {
            return false;
        }

        if (format.Length == 1)
        {
            return !TimeStandardLetters.Contains(format[0], StringComparison.Ordinal);
        }

        var index = 0;
        while (index < format.Length)
        {
            var current = format[index];
            switch (current)
            {
                case 'h' or 'm' or 's' or 'f' or 'F' or 'd':
                    var run = RunLength(format, index);
                    if (run > RunLimit(current))
                    {
                        return true;
                    }

                    index += run;
                    break;
                case '\'' or '"':
                    if (!SkipQuoted(format, ref index))
                    {
                        return true;
                    }

                    break;
                case '%':
                    if (index + 1 >= format.Length || !TimeCustomLetters.Contains(format[index + 1], StringComparison.Ordinal))
                    {
                        return true;
                    }

                    index += 2;
                    break;
                case '\\':
                    if (index + 1 >= format.Length)
                    {
                        return true;
                    }

                    index += 2;
                    break;
                default:
                    return true;
            }
        }

        return false;
    }

    private static int RunLimit(char specifier) => specifier switch
    {
        'f' or 'F' => MaximumFractionDigits,
        'd' => MaximumDayDigits,
        _ => MaximumClockDigits,
    };

    private static int RunLength(string format, int start)
    {
        var end = start;
        while (end < format.Length && format[end] == format[start])
        {
            end++;
        }

        return end - start;
    }

    private static bool SkipQuoted(string format, ref int index)
    {
        var quote = format[index];
        var cursor = index + 1;
        while (cursor < format.Length)
        {
            if (format[cursor] == quote)
            {
                index = cursor + 1;
                return true;
            }

            cursor += format[cursor] == '\\' ? 2 : 1;
        }

        return false;
    }
}
