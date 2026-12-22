using System.Globalization;
using System.Numerics;

namespace SilentScan.Core.Optimizer.Ir;

public readonly record struct ConstantResult(RuleConstant Value, FoldError? Error);

public static class ConstantEvaluator
{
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

    private const int PipesOperation = 0xe;

    private const byte NullTag = 0xff;

    private const byte EncryptedBit = 0x10;

    private const char LastAscii = '\u007f';

    private static readonly FoldError ArithmeticOverflow = new(81, 15);

    private static readonly FoldError DivideByZero = new(81, 34);

    private static readonly FoldError NarrowOverflow = new(2, 20);

    private readonly record struct Exact(BigInteger Unscaled, int Scale);

    public static ConstantResult? Evaluate(BoundExpression expr)
    {
        ArgumentNullException.ThrowIfNull(expr);
        var constants = new BoundConstant[expr.Children.Length];
        for (var index = 0; index < constants.Length; index++)
        {
            if (expr.Children[index]?.Operator is not BoundConstant constant || IsEncrypted(constant.Type))
            {
                return null;
            }

            constants[index] = constant;
        }

        if (IsEncrypted(expr.Operator.Type))
        {
            return null;
        }

        return expr.Operator switch
        {
            ArithmeticOperator arithmetic when constants.Length is 1 or 2 => Arithmetic(arithmetic, constants),
            ConvertOperator convert when constants.Length == 1 => Conversion(convert, constants[0]),
            BoundComparison comparison when constants.Length == 2 => Comparison(comparison.Kind, constants[0], constants[1]),
            _ => null,
        };
    }

    private static ConstantResult? Arithmetic(ArithmeticOperator arithmetic, BoundConstant[] constants)
    {
        var type = arithmetic.Type;
        var operation = arithmetic.Operation;
        var unary = operation is NegateOperation or ComplementOperation;
        if (unary != (constants.Length == 1))
        {
            return null;
        }

        var characters = IsCharacter(type.Xvt);
        if (!characters && !IsExact(type.Xvt))
        {
            return null;
        }

        if (constants.Any(constant => !constant.Value.IsNull && !(characters ? IsCharacter(constant.Type.Xvt) : IsExact(constant.Type.Xvt))))
        {
            return null;
        }

        if (characters && operation is not (AddOperation or PipesOperation))
        {
            return null;
        }

        if (constants.Any(constant => constant.Value.IsNull))
        {
            return Null();
        }

        if (characters)
        {
            return Concatenate(type, constants[0], constants[1]);
        }

        if (Number(constants[0]) is not { } left)
        {
            return null;
        }

        var right = default(Exact);
        if (!unary)
        {
            if (Number(constants[1]) is not { } found)
            {
                return null;
            }

            right = found;
        }

        if (IsInteger(type.Xvt))
        {
            return constants.All(constant => IsInteger(constant.Type.Xvt)) ? IntegerArithmetic(type.Xvt, operation, left.Unscaled, right.Unscaled) : null;
        }

        return DecimalArithmetic(type, operation, left, right);
    }

    private static ConstantResult? IntegerArithmetic(byte xvt, int operation, BigInteger left, BigInteger right)
    {
        if (xvt == TdsTypeCode.Bit)
        {
            return operation switch
            {
                AndOperation => WholeResult(xvt, left & right),
                OrOperation => WholeResult(xvt, left | right),
                XorOperation => WholeResult(xvt, left ^ right),
                ComplementOperation => WholeResult(xvt, BigInteger.One - left),
                _ => null,
            };
        }

        switch (operation)
        {
            case AddOperation:
                return WholeResult(xvt, left + right);
            case SubtractOperation:
                return WholeResult(xvt, left - right);
            case MultiplyOperation:
                return WholeResult(xvt, left * right);
            case DivideOperation:
                return right.IsZero ? Failed(DivideByZero) : WholeResult(xvt, BigInteger.Divide(left, right));
            case ModuloOperation:
                if (right.IsZero)
                {
                    return Failed(DivideByZero);
                }

                return right == BigInteger.MinusOne && left == Range(xvt).Minimum ? null : WholeResult(xvt, BigInteger.Remainder(left, right));
            case NegateOperation:
                return WholeResult(xvt, -left);
            case AndOperation:
                return WholeResult(xvt, left & right);
            case OrOperation:
                return WholeResult(xvt, left | right);
            case XorOperation:
                return WholeResult(xvt, left ^ right);
            case ComplementOperation:
                return WholeResult(xvt, xvt == TdsTypeCode.TinyInt ? byte.MaxValue - left : -left - BigInteger.One);
            default:
                return null;
        }
    }

    private static ConstantResult? DecimalArithmetic(TypeInfo type, int operation, Exact left, Exact right)
    {
        int scale = type.Scale;
        var aligned = Math.Max(left.Scale, right.Scale);
        switch (operation)
        {
            case AddOperation or SubtractOperation:
                if (scale < aligned)
                {
                    return null;
                }

                var first = left.Unscaled * Power(scale - left.Scale);
                var second = right.Unscaled * Power(scale - right.Scale);
                return ExactResult(type, operation == AddOperation ? first + second : first - second);
            case MultiplyOperation:
                return scale < left.Scale + right.Scale
                    ? null
                    : ExactResult(type, left.Unscaled * right.Unscaled * Power(scale - left.Scale - right.Scale));
            case DivideOperation:
                if (right.Unscaled.IsZero)
                {
                    return Failed(DivideByZero);
                }

                var shift = scale - left.Scale + right.Scale;
                if (shift < 0)
                {
                    return null;
                }

                var quotient = BigInteger.DivRem(left.Unscaled * Power(shift), right.Unscaled, out var rest);
                return rest.IsZero ? ExactResult(type, quotient) : null;
            case ModuloOperation:
                if (right.Unscaled.IsZero)
                {
                    return Failed(DivideByZero);
                }

                if (scale < aligned)
                {
                    return null;
                }

                var remainder = BigInteger.Remainder(left.Unscaled * Power(aligned - left.Scale), right.Unscaled * Power(aligned - right.Scale));
                return ExactResult(type, remainder * Power(scale - aligned));
            case NegateOperation:
                return scale < left.Scale ? null : ExactResult(type, -left.Unscaled * Power(scale - left.Scale));
            default:
                return null;
        }
    }

    private static ConstantResult? Concatenate(TypeInfo type, BoundConstant left, BoundConstant right)
    {
        if (left.Value.Text is not { } first || right.Value.Text is not { } second)
        {
            return null;
        }

        var unicode = IsUnicode(type.Xvt);
        if ((!unicode || !IsUnicode(left.Type.Xvt)) && !IsAscii(first))
        {
            return null;
        }

        if ((!unicode || !IsUnicode(right.Type.Xvt)) && !IsAscii(second))
        {
            return null;
        }

        var text = first + second;
        var capacity = type.Length / Width(type.Xvt);
        if (text.Length > capacity)
        {
            return null;
        }

        return Characters(type.Xvt, IsFixed(type.Xvt) ? text.PadRight(capacity) : text);
    }

    private static ConstantResult? Conversion(ConvertOperator convert, BoundConstant source)
    {
        var type = convert.Type;
        if (type.Xvt is TdsTypeCode.SqlVariant or TdsTypeCode.UserDefined or TdsTypeCode.Xml or TdsTypeCode.Json
            || source.Type.Xvt is TdsTypeCode.SqlVariant or TdsTypeCode.UserDefined or TdsTypeCode.Xml or TdsTypeCode.Json)
        {
            return null;
        }

        if (source.Value.IsNull)
        {
            return Null();
        }

        var result = IsExact(source.Type.Xvt)
            ? FromNumber(type, source)
            : IsCharacter(source.Type.Xvt)
                ? FromCharacters(type, source)
                : null;
        return result is { Error: not null } && convert is BoundConvert { Inserted: false } ? null : result;
    }

    private static ConstantResult? FromNumber(TypeInfo type, BoundConstant source)
    {
        if (Number(source) is not { } number)
        {
            return null;
        }

        if (type.Xvt == TdsTypeCode.Bit)
        {
            return WholeResult(type.Xvt, number.Unscaled.IsZero ? BigInteger.Zero : BigInteger.One);
        }

        if (IsInteger(type.Xvt))
        {
            return WholeResult(type.Xvt, BigInteger.Divide(number.Unscaled, Power(number.Scale)));
        }

        if (IsDecimal(type.Xvt))
        {
            return ExactResult(type, Rescale(number, type.Scale));
        }

        if (!IsCharacter(type.Xvt))
        {
            return null;
        }

        var scale = IsDecimal(source.Type.Xvt) ? source.Type.Scale : 0;
        if (scale < number.Scale)
        {
            return null;
        }

        var text = Format(number.Unscaled * Power(scale - number.Scale), scale);
        var capacity = type.Length / Width(type.Xvt);
        if (text.Length > capacity)
        {
            return null;
        }

        return Characters(type.Xvt, IsFixed(type.Xvt) ? text.PadRight(capacity) : text);
    }

    private static ConstantResult? FromCharacters(TypeInfo type, BoundConstant source)
    {
        if (source.Value.Text is not { } text || (!IsUnicode(source.Type.Xvt) && !IsAscii(text)))
        {
            return null;
        }

        if (IsCharacter(type.Xvt))
        {
            if (!IsUnicode(type.Xvt) && !IsAscii(text))
            {
                return null;
            }

            var capacity = type.Length / Width(type.Xvt);
            if (text.Length > capacity)
            {
                if (text.Any(char.IsSurrogate))
                {
                    return null;
                }

                text = text[..capacity];
            }

            return Characters(type.Xvt, IsFixed(type.Xvt) ? text.PadRight(capacity) : text);
        }

        var trimmed = text.Trim(' ');
        if (IsInteger(type.Xvt))
        {
            if (trimmed.Length == 0)
            {
                return WholeResult(type.Xvt, BigInteger.Zero);
            }

            var digits = trimmed[0] is '+' or '-' ? trimmed[1..] : trimmed;
            if (digits.Length == 0 || !digits.All(char.IsAsciiDigit) || (type.Xvt == TdsTypeCode.Bit && trimmed.Length != digits.Length))
            {
                return null;
            }

            var value = BigInteger.Parse(trimmed, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture);
            return WholeResult(type.Xvt, type.Xvt == TdsTypeCode.Bit && !value.IsZero ? BigInteger.One : value);
        }

        if (!IsDecimal(type.Xvt) || Parse(trimmed.StartsWith('+') ? trimmed[1..] : trimmed) is not { } number || number.Scale > type.Scale)
        {
            return null;
        }

        return ExactResult(type, Rescale(number, type.Scale)) is { Error: null } converted ? converted : null;
    }

    private static ConstantResult? Comparison(int kind, BoundConstant left, BoundConstant right)
    {
        if (left.Value.IsNull || right.Value.IsNull
            || kind is not (BoundComparison.LessKind or OperatorTypeCallbacks.EqualKind or BoundComparison.LessOrEqualKind
                or BoundComparison.GreaterKind or OperatorTypeCallbacks.NotEqualKind or BoundComparison.GreaterOrEqualKind))
        {
            return null;
        }

        int order;
        if (IsExact(left.Type.Xvt) && IsExact(right.Type.Xvt))
        {
            if (Number(left) is not { } first || Number(right) is not { } second)
            {
                return null;
            }

            var scale = Math.Max(first.Scale, second.Scale);
            order = (first.Unscaled * Power(scale - first.Scale)).CompareTo(second.Unscaled * Power(scale - second.Scale));
        }
        else if (IsCharacter(left.Type.Xvt) && IsCharacter(right.Type.Xvt))
        {
            if (left.Value.Text is not { } first || right.Value.Text is not { } second
                || (!(IsUnicode(left.Type.Xvt) && IsUnicode(right.Type.Xvt)) && !(IsAscii(first) && IsAscii(second)))
                || !string.Equals(first.TrimEnd(' '), second.TrimEnd(' '), StringComparison.Ordinal))
            {
                return null;
            }

            order = 0;
        }
        else
        {
            return null;
        }

        var truth = kind switch
        {
            BoundComparison.LessKind => order < 0,
            OperatorTypeCallbacks.EqualKind => order == 0,
            BoundComparison.LessOrEqualKind => order <= 0,
            BoundComparison.GreaterKind => order > 0,
            OperatorTypeCallbacks.NotEqualKind => order != 0,
            _ => order >= 0,
        };
        return WholeResult(TdsTypeCode.Bit, truth ? BigInteger.One : BigInteger.Zero);
    }

    private static Exact? Number(BoundConstant constant)
    {
        var text = constant.Value.Text
            ?? (IsInteger(constant.Type.Xvt) ? constant.Value.Value.ToString(CultureInfo.InvariantCulture) : null);
        if (text is null || Parse(text) is not { } number)
        {
            return null;
        }

        return IsInteger(constant.Type.Xvt) && number.Scale != 0 ? null : number;
    }

    private static Exact? Parse(string text)
    {
        var negative = text.StartsWith('-');
        var body = negative ? text[1..] : text;
        var point = body.IndexOf('.', StringComparison.Ordinal);
        var digits = point < 0 ? body : body.Remove(point, 1);
        if (digits.Length == 0 || !digits.All(char.IsAsciiDigit))
        {
            return null;
        }

        var unscaled = BigInteger.Parse(digits, NumberStyles.None, CultureInfo.InvariantCulture);
        return new Exact(negative ? -unscaled : unscaled, point < 0 ? 0 : body.Length - point - 1);
    }

    private static BigInteger Rescale(Exact number, int scale)
    {
        if (scale >= number.Scale)
        {
            return number.Unscaled * Power(scale - number.Scale);
        }

        var divisor = Power(number.Scale - scale);
        var quotient = BigInteger.DivRem(number.Unscaled, divisor, out var rest);
        return BigInteger.Abs(rest) * 2 >= divisor ? quotient + number.Unscaled.Sign : quotient;
    }

    private static string Format(BigInteger unscaled, int scale)
    {
        var digits = BigInteger.Abs(unscaled).ToString(CultureInfo.InvariantCulture).PadLeft(scale + 1, '0');
        var text = scale == 0 ? digits : digits[..^scale] + "." + digits[^scale..];
        return unscaled.Sign < 0 ? "-" + text : text;
    }

    private static BigInteger Power(int exponent) => BigInteger.Pow(10, exponent);

    private static (BigInteger Minimum, BigInteger Maximum) Range(byte xvt) => xvt switch
    {
        TdsTypeCode.Bit => (BigInteger.Zero, BigInteger.One),
        TdsTypeCode.TinyInt => (byte.MinValue, byte.MaxValue),
        TdsTypeCode.SmallInt => (short.MinValue, short.MaxValue),
        TdsTypeCode.SqlInt => (int.MinValue, int.MaxValue),
        _ => (long.MinValue, long.MaxValue),
    };

    private static ConstantResult WholeResult(byte xvt, BigInteger value)
    {
        var (minimum, maximum) = Range(xvt);
        if (value < minimum || value > maximum)
        {
            return Failed(xvt is TdsTypeCode.TinyInt or TdsTypeCode.SmallInt ? NarrowOverflow : ArithmeticOverflow);
        }

        var number = value >= int.MinValue && value <= int.MaxValue ? (int)value : 0;
        return new ConstantResult(new RuleConstant(true, false, number, 0, value.ToString(CultureInfo.InvariantCulture)), null);
    }

    private static ConstantResult ExactResult(TypeInfo type, BigInteger unscaled) =>
        BigInteger.Abs(unscaled) >= Power(type.Precision)
            ? Failed(ArithmeticOverflow)
            : new ConstantResult(new RuleConstant(true, false, 0, 0, Format(unscaled, type.Scale)), null);

    private static ConstantResult Characters(byte xvt, string text) =>
        new(new RuleConstant(true, false, 0, 0, text, text.Length * Width(xvt)), null);

    private static ConstantResult Null() => new(new RuleConstant(true, true, 0, NullTag), null);

    private static ConstantResult Failed(FoldError error) => new(default, error);

    private static bool IsEncrypted(TypeInfo type) => type.Xvt != TdsTypeCode.UserDefined && (type.Flags & EncryptedBit) != 0;

    private static bool IsInteger(byte xvt) =>
        xvt is TdsTypeCode.Bit or TdsTypeCode.TinyInt or TdsTypeCode.SmallInt or TdsTypeCode.SqlInt or TdsTypeCode.BigInt;

    private static bool IsDecimal(byte xvt) => xvt is TdsTypeCode.SqlDecimal or TdsTypeCode.Numeric;

    private static bool IsExact(byte xvt) => IsInteger(xvt) || IsDecimal(xvt);

    private static bool IsUnicode(byte xvt) => xvt is TdsTypeCode.NVarChar or TdsTypeCode.NChar;

    private static bool IsCharacter(byte xvt) => IsUnicode(xvt) || xvt is TdsTypeCode.VarChar or TdsTypeCode.SqlChar;

    private static bool IsFixed(byte xvt) => xvt is TdsTypeCode.SqlChar or TdsTypeCode.NChar;

    private static int Width(byte xvt) => IsUnicode(xvt) ? 2 : 1;

    private static bool IsAscii(string text) => text.All(character => character <= LastAscii);
}
