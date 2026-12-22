using System.Globalization;
using SilentScan.Core.Rules;

namespace SilentScan.Core.Optimizer.Ir;

public readonly record struct BinaryContent(string Hex)
{
    public override string ToString() => "0x" + Hex;
}

public static class ConstantEvaluation
{
    private const byte BigIntCode = 0x7f;

    private const byte BitCode = 0x68;

    private const byte FloatCode = 0x3e;

    private const byte RealCode = 0x3b;

    private const int MoneyScale = 4;

    private const int AddOperation = 0;

    private const int SubtractOperation = 1;

    private const int MultiplyOperation = 2;

    private const int DivideOperation = 3;

    private const int ModuloOperation = 4;

    private const int NegateOperation = 5;

    private const int AndOperation = 7;

    private const int OrOperation = 8;

    private const int XorOperation = 9;

    private const int ComplementOperation = 10;

    private const int PipeConcatenationOperation = 14;

    public static FoldedValue? Evaluate(BoundExpression node, IReadOnlyList<BoundConstant> arguments)
    {
        ArgumentNullException.ThrowIfNull(node);
        ArgumentNullException.ThrowIfNull(arguments);
        var values = new FoldedValue[arguments.Count];
        for (var index = 0; index < arguments.Count; index++)
        {
            if (Read(arguments[index]) is not { } value)
            {
                if (node.Operator is BoundComparison { Kind: OperatorTypeCallbacks.NullTestKind or OperatorTypeCallbacks.NullTestNegatedKind })
                {
                    value = new FoldedValue(arguments[index].Value.IsNull ? null : true);
                }
                else
                {
                    return null;
                }
            }

            values[index] = value;
        }

        return node.Operator switch
        {
            BoundComparison comparison => Compare(comparison.Kind, values),
            BoundLogical => values[0].Content is bool truth ? FoldedValue.Truth(!truth) : values[0].Content is null ? FoldedValue.Null : null,
            ArithmeticOperator arithmetic => Arithmetic(arithmetic.Operation, values, node.Operator.Type),
            BoundConvert => Convert(values[0], node.Operator.Type),
            BoundCollate => values[0],
            BoundIntrinsic intrinsic => Intrinsic(intrinsic.Entry.Name, values, node),
            _ => null,
        };
    }

    public static FoldedValue? Read(BoundConstant constant)
    {
        ArgumentNullException.ThrowIfNull(constant);
        if (constant.Value.IsNull)
        {
            return FoldedValue.Null;
        }

        if (constant.Value.Text is not { } text)
        {
            return null;
        }

        var type = constant.Type;
        if (type.Xvt == BitCode && constant.ProducedByFold)
        {
            return FoldedValue.Truth(constant.Value.Value != 0);
        }

        if (IsExact(type.Xvt))
        {
            var digits = string.Concat(text.Where(character => CharUnicodeInfo.GetUnicodeCategory(character) != UnicodeCategory.CurrencySymbol));
            return decimal.TryParse(digits, NumberStyles.Float, CultureInfo.InvariantCulture, out var exact) ? new FoldedValue(exact) : null;
        }

        if (type.Xvt is FloatCode or RealCode)
        {
            return double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var approximate) ? new FoldedValue(approximate) : null;
        }

        if (IsCharacterCode(type.Xvt))
        {
            return new FoldedValue(text);
        }

        return IsBinaryCode(type.Xvt) && text.StartsWith("0x", StringComparison.OrdinalIgnoreCase)
            ? new FoldedValue(new BinaryContent(Even(text[2..]).ToUpperInvariant()))
            : null;
    }

    private static string Even(string hex) => hex.Length % 2 == 0 ? hex : "0" + hex;

    private static bool IsInteger(byte xvt) => xvt is TdsTypeCode.TinyInt or TdsTypeCode.SmallInt or TdsTypeCode.SqlInt or BigIntCode;

    private static bool IsExact(byte xvt) =>
        IsInteger(xvt) || xvt is BitCode or TdsTypeCode.Numeric or TdsTypeCode.SqlDecimal or TdsTypeCode.Money or TdsTypeCode.SmallMoney;

    private static bool IsCharacterCode(byte xvt) => xvt is TdsTypeCode.SqlChar or TdsTypeCode.VarChar or TdsTypeCode.NChar or TdsTypeCode.NVarChar;

    private static bool IsBinaryCode(byte xvt) => xvt is TdsTypeCode.Binary or TdsTypeCode.VarBinary;

    private static FoldedValue? Compare(int kind, FoldedValue[] values)
    {
        if (kind is OperatorTypeCallbacks.NullTestKind or OperatorTypeCallbacks.NullTestNegatedKind)
        {
            return FoldedValue.Truth(values[0].Content is null == (kind == OperatorTypeCallbacks.NullTestKind));
        }

        if (values[0].Content is null || values[1].Content is null)
        {
            return FoldedValue.Null;
        }

        if (Order(values[0].Content!, values[1].Content!) is not { } order)
        {
            return null;
        }

        return kind switch
        {
            OperatorTypeCallbacks.EqualKind => FoldedValue.Truth(order == 0),
            OperatorTypeCallbacks.NotEqualKind => FoldedValue.Truth(order != 0),
            BoundComparison.LessKind => FoldedValue.Truth(order < 0),
            BoundComparison.LessOrEqualKind => FoldedValue.Truth(order <= 0),
            BoundComparison.GreaterKind => FoldedValue.Truth(order > 0),
            BoundComparison.GreaterOrEqualKind => FoldedValue.Truth(order >= 0),
            _ => null,
        };
    }

    private static int? Order(object first, object second) => (first, second) switch
    {
        (decimal a, decimal b) => a.CompareTo(b),
        (double a, double b) => a.CompareTo(b),
        (decimal a, double b) => ((double)a).CompareTo(b),
        (double a, decimal b) => a.CompareTo((double)b),
        (bool a, bool b) => a.CompareTo(b),
        (string a, string b) => OrderStrings(a.TrimEnd(' '), b.TrimEnd(' ')),
        (BinaryContent a, BinaryContent b) => a.Hex.Length == b.Hex.Length ? Math.Sign(string.CompareOrdinal(a.Hex, b.Hex)) : null,
        _ => null,
    };

    private static int? OrderStrings(string first, string second)
    {
        if (string.Equals(first, second, StringComparison.Ordinal))
        {
            return 0;
        }

        if (!first.All(char.IsAsciiLetterOrDigit) || !second.All(char.IsAsciiLetterOrDigit)
            || string.Equals(first, second, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        return Math.Sign(string.Compare(first, second, StringComparison.OrdinalIgnoreCase));
    }

    private static FoldedValue? Arithmetic(int operation, FoldedValue[] values, TypeInfo type)
    {
        if (values.Any(value => value.Content is null))
        {
            return FoldedValue.Null;
        }

        try
        {
            if (values.Length == 1)
            {
                return (operation, values[0].Content) switch
                {
                    (NegateOperation, decimal value) => Fit(-value, type),
                    (NegateOperation, double value) => new FoldedValue(-value),
                    (ComplementOperation, decimal value) => Complement((long)value, type),
                    _ => null,
                };
            }

            return (values[0].Content, values[1].Content) switch
            {
                (string a, string b) when operation is AddOperation or PipeConcatenationOperation => new FoldedValue(Truncate(a + b, type)),
                (decimal a, decimal b) => ExactArithmetic(operation, a, b, type),
                (double a, double b) => Approximate(operation, a, b),
                _ => null,
            };
        }
        catch (OverflowException)
        {
            return FoldedValue.Failed;
        }
    }

    private static FoldedValue? Complement(long value, TypeInfo type) => type.Xvt switch
    {
        TdsTypeCode.TinyInt => new FoldedValue((decimal)(byte)~value),
        BitCode => new FoldedValue(value == 0 ? 1m : 0m),
        _ => new FoldedValue((decimal)~value),
    };

    private static FoldedValue? ExactArithmetic(int operation, decimal first, decimal second, TypeInfo type)
    {
        if (second == 0 && operation is DivideOperation or ModuloOperation)
        {
            return FoldedValue.Failed;
        }

        decimal? result = operation switch
        {
            AddOperation => first + second,
            SubtractOperation => first - second,
            MultiplyOperation => first * second,
            DivideOperation => IsInteger(type.Xvt) ? decimal.Truncate(first / second) : first / second,
            ModuloOperation => first % second,
            AndOperation => (long)first & (long)second,
            OrOperation => (long)first | (long)second,
            XorOperation => (long)first ^ (long)second,
            _ => null,
        };
        return result is { } value ? Fit(value, type) : null;
    }

    private static FoldedValue? Approximate(int operation, double first, double second)
    {
        double? result = operation switch
        {
            AddOperation => first + second,
            SubtractOperation => first - second,
            MultiplyOperation => first * second,
            DivideOperation when second != 0 => first / second,
            _ => null,
        };
        return result is { } value && double.IsFinite(value) ? new FoldedValue(value) : null;
    }

    private static FoldedValue? Fit(decimal value, TypeInfo type) => type.Xvt switch
    {
        TdsTypeCode.TinyInt => InRange(value, byte.MinValue, byte.MaxValue),
        TdsTypeCode.SmallInt => InRange(value, short.MinValue, short.MaxValue),
        TdsTypeCode.SqlInt => InRange(value, int.MinValue, int.MaxValue),
        BigIntCode => InRange(value, long.MinValue, long.MaxValue),
        BitCode => new FoldedValue(value == 0 ? 0m : 1m),
        TdsTypeCode.Money or TdsTypeCode.SmallMoney => new FoldedValue(decimal.Round(value, MoneyScale, MidpointRounding.AwayFromZero)),
        TdsTypeCode.Numeric or TdsTypeCode.SqlDecimal => Scaled(value, type),
        _ => null,
    };

    private static FoldedValue? InRange(decimal value, decimal lowest, decimal highest)
    {
        var whole = decimal.Truncate(value);
        return whole >= lowest && whole <= highest ? new FoldedValue(whole) : FoldedValue.Failed;
    }

    private static FoldedValue? Scaled(decimal value, TypeInfo type)
    {
        var rounded = decimal.Round(value, Math.Min((int)type.Scale, 28), MidpointRounding.AwayFromZero);
        var digits = decimal.Truncate(Math.Abs(rounded));
        var wholeDigits = digits == 0 ? 0 : digits.ToString(CultureInfo.InvariantCulture).Length;
        return wholeDigits <= type.Precision - type.Scale ? new FoldedValue(rounded) : FoldedValue.Failed;
    }

    private static string Truncate(string value, TypeInfo type)
    {
        var characters = type.Xvt is TdsTypeCode.NChar or TdsTypeCode.NVarChar ? type.Length / 2 : type.Length;
        if (value.Length > characters)
        {
            return value[..characters];
        }

        return type.Xvt is TdsTypeCode.SqlChar or TdsTypeCode.NChar ? value.PadRight(characters) : value;
    }

    private static FoldedValue? Convert(FoldedValue value, TypeInfo target)
    {
        if (value.Content is null)
        {
            return FoldedValue.Null;
        }

        if (IsExact(target.Xvt))
        {
            return value.Content switch
            {
                decimal exact => Fit(exact, target),
                string text when decimal.TryParse(text, NumberStyles.AllowLeadingSign | NumberStyles.AllowLeadingWhite | NumberStyles.AllowTrailingWhite, CultureInfo.InvariantCulture, out var parsed) => Fit(parsed, target),
                string text when text.Any(character => char.IsLetter(character) && character is not ('e' or 'E')) => FoldedValue.Failed,
                _ => null,
            };
        }

        if (target.Xvt is FloatCode or RealCode)
        {
            return value.Content switch
            {
                decimal exact => new FoldedValue((double)exact),
                double approximate => new FoldedValue(approximate),
                _ => null,
            };
        }

        if (IsCharacterCode(target.Xvt))
        {
            return value.Content switch
            {
                string text => new FoldedValue(Truncate(text, target)),
                decimal exact when exact == decimal.Truncate(exact) && exact.ToString(CultureInfo.InvariantCulture) is var written
                    && Truncate(written, target).TrimEnd(' ') == written => new FoldedValue(Truncate(written, target)),
                _ => null,
            };
        }

        if (IsBinaryCode(target.Xvt) && value.Content is BinaryContent bytes)
        {
            var wanted = target.Length * 2;
            var held = bytes.Hex.Length > wanted ? bytes.Hex[..wanted] : bytes.Hex;
            return new FoldedValue(new BinaryContent(target.Xvt == TdsTypeCode.Binary ? held.PadRight(wanted, '0') : held));
        }

        return null;
    }

    private static FoldedValue? Intrinsic(string name, FoldedValue[] values, BoundExpression node)
    {
        if (name.Equals("isnull", StringComparison.OrdinalIgnoreCase))
        {
            return values[0].Content is null ? values[1] : values[0];
        }

        if (values.Any(value => value.Content is null))
        {
            return FoldedValue.Null;
        }

        var type = node.Operator.Type;
        return (name.ToUpperInvariant(), values[0].Content) switch
        {
            ("LEN", string text) => Fit(text.TrimEnd(' ').Length, type),
            ("UPPER", string text) when text.All(char.IsAscii) => new FoldedValue(text.ToUpperInvariant()),
            ("LOWER", string text) when text.All(char.IsAscii) => new FoldedValue(text.ToLowerInvariant()),
            ("LTRIM", string text) => new FoldedValue(text.TrimStart(' ')),
            ("RTRIM", string text) => new FoldedValue(text.TrimEnd(' ')),
            ("LEFT", string text) when values[1].Content is decimal count and >= 0 => new FoldedValue(text[..(int)Math.Min(count, text.Length)]),
            ("RIGHT", string text) when values[1].Content is decimal count and >= 0 => new FoldedValue(text[^(int)Math.Min(count, text.Length)..]),
            ("ABS", decimal number) => Fit(Math.Abs(number), type),
            ("ROUND", decimal number) when values[1].Content is decimal places and >= 0 and <= 28 =>
                Fit(decimal.Round(number, (int)places, MidpointRounding.AwayFromZero), type),
            _ => null,
        };
    }
}
