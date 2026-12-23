using SilentScan.Core.Optimizer.Algebrizer;
using SilentScan.Core.Optimizer.Ir;
using SilentScan.Core.TypeInference;

namespace SilentScan.Core.Optimizer.Engine.Cardinality;

internal readonly record struct IntrinsicShape(ScalarOp Variable, bool Increasing, bool Injective, bool Discrete);

internal static class IntrinsicStatsInfo
{
    private static readonly HashSet<string> NonMonotoneFunctions = new(StringComparer.OrdinalIgnoreCase)
    {
        "ABS", "ASCII", "BINARY_CHECKSUM", "CHAR", "CHARINDEX", "CHECKSUM", "COS", "COT", "DATALENGTH", "DATENAME",
        "DIFFERENCE", "FORMAT", "HASHBYTES", "LEN", "LOWER", "LTRIM", "NCHAR", "PATINDEX", "QUOTENAME", "REPLACE",
        "REPLICATE", "REVERSE", "RIGHT", "RTRIM", "SIN", "SOUNDEX", "SPACE", "SQUARE", "STR", "STUFF", "TAN", "TRIM",
        "UNICODE", "UPPER",
    };

    private static readonly Dictionary<int, (long Low, long High)> DatePartRanges = new()
    {
        [1] = (1, 4),
        [2] = (1, 12),
        [3] = (1, 7),
        [4] = (1, 31),
        [5] = (1, 365),
        [6] = (0, 23),
        [7] = (0, 59),
        [8] = (0, 59),
        [9] = (0, 999),
        [10] = (1, 53),
        [11] = (1, 53),
        [12] = (0, 999999),
        [13] = (0, 999999900),
        [14] = (-840, 840),
    };

    public static ColRefId? PreservedColumn(ScaIntrinsic function, ColRefTable colRefs)
    {
        if (function.Arguments.Count != 1 || !KeepsStringValues(function))
        {
            return null;
        }

        var column = function.Arguments[0] switch
        {
            ScaColRef reference => reference.ColRef,
            ScaIntrinsic inner => PreservedColumn(inner, colRefs),
            _ => null,
        };
        if (column is not { } id || colRefs.Get(id).Type is not { } type || !IsShortString(type))
        {
            return null;
        }

        return function.FunctionName.Equals("RTRIM", StringComparison.OrdinalIgnoreCase) || IgnoresCase(type) ? id : null;
    }

    public static (long Low, long High)? BoundedRange(ScaIntrinsic function)
    {
        var part = function.FunctionName.ToUpperInvariant() switch
        {
            "MONTH" when function.Arguments.Count == 1 => DatePartKeywords.ValueOf("month"),
            "DAY" when function.Arguments.Count == 1 => DatePartKeywords.ValueOf("day"),
            "DATEPART" when function.Arguments.Count == 2 && function.Arguments[0] is ScaConst { Value: string keyword } =>
                DatePartKeywords.ValueOf(keyword),
            _ => null,
        };
        return part is { } code && DatePartRanges.TryGetValue(code, out var range) ? range : null;
    }

    public static bool IsNumericCheck(ScaIntrinsic function) =>
        function.FunctionName.Equals("ISNUMERIC", StringComparison.OrdinalIgnoreCase);

    public static bool IsNotMonotone(ScaIntrinsic function) =>
        NonMonotoneFunctions.Contains(function.FunctionName)
        && (!KeepsStringValues(function)
            || function.Arguments.Count != 1
            || function.Arguments[0] is ScaColRef
            || (function.Arguments[0] is ScaIntrinsic inner && IsNotMonotone(inner)));

    public static IntrinsicShape? Monotone(ScaIntrinsic function, ColRefTable colRefs)
    {
        var variable = -1;
        for (var i = 0; i < function.Arguments.Count; i++)
        {
            if (function.Arguments[i].UsedColRefs().IsEmpty)
            {
                continue;
            }

            if (variable >= 0)
            {
                return null;
            }

            variable = i;
        }

        if (variable < 0 || IsLarge(function.Arguments[variable], colRefs) || IsLarge(function, colRefs))
        {
            return null;
        }

        var shape = function.Arguments.Count == 1
            ? SingleInput(function, colRefs)
            : SeveralInputs(function, variable, colRefs);
        return shape is { } known
            ? new IntrinsicShape(function.Arguments[variable], known.Increasing, known.Injective, known.Discrete)
            : null;
    }

    private static (bool Increasing, bool Injective, bool Discrete)? SingleInput(ScaIntrinsic function, ColRefTable colRefs)
    {
        switch (function.FunctionName.ToUpperInvariant())
        {
            case "ASIN" or "ATAN" or "LOG" or "LOG10" or "EXP" or "SQRT":
                return (true, true, false);
            case "ACOS":
                return (false, true, false);
            case "CEILING" or "FLOOR" or "SIGN":
                return (true, false, true);
            case "YEAR":
                return (true, false, true);
            case "DEGREES" or "RADIANS":
                var integral = ScalarTypeBinder.InferType(function, colRefs) is { Category: SqlTypeCategory.TinyInt or SqlTypeCategory.SmallInt or SqlTypeCategory.Int or SqlTypeCategory.BigInt };
                return (true, !integral, integral);
            case "RTRIM" or "UPPER" or "LOWER" when PreservedColumn(function, colRefs) is not null:
                return (true, false, false);
            default:
                return null;
        }
    }

    private static (bool Increasing, bool Injective, bool Discrete)? SeveralInputs(ScaIntrinsic function, int variable, ColRefTable colRefs)
    {
        var count = function.Arguments.Count;
        switch (function.FunctionName.ToUpperInvariant())
        {
            case "DATEADD" when count == 3 && variable is 1 or 2:
                return (true, true, false);
            case "DATEDIFF" or "DATEDIFF_BIG" when count == 3 && variable is 1 or 2:
                return (variable == 2, false, true);
            case "DATEPART" when count == 2 && variable == 1
                && function.Arguments[0] is ScaConst { Value: string keyword } && DatePartKeywords.ValueOf(keyword) == 0:
                return (true, false, true);
            case "ROUND" when count is 2 or 3 && variable == 0 && Number(function.Arguments[1], colRefs) is { } length:
                return (true, false, length <= 0.0);
            case "SUBSTRING" when count == 3 && variable == 0 && Number(function.Arguments[1], colRefs) is 1.0:
                return (true, false, false);
            case "LEFT" when count == 2 && variable == 0:
                return (true, false, false);
            case "POWER" when count == 2:
                return PowerShape(function, variable, colRefs);
            case "LOG" when count == 2:
                return LogarithmShape(function, variable, colRefs);
            default:
                return null;
        }
    }

    private static (bool Increasing, bool Injective, bool Discrete)? PowerShape(ScaIntrinsic function, int variable, ColRefTable colRefs)
    {
        if (Number(function.Arguments[1 - variable], colRefs) is not { } constant)
        {
            return null;
        }

        if (variable == 0)
        {
            return (constant > 0.0, constant != 0.0, false);
        }

        return constant > 0.0 ? (constant > 1.0, constant != 1.0, false) : null;
    }

    private static (bool Increasing, bool Injective, bool Discrete)? LogarithmShape(ScaIntrinsic function, int variable, ColRefTable colRefs)
    {
        var other = function.Arguments[1 - variable];
        var constant = other is ScaConst { IsNull: true } ? Math.E : Number(other, colRefs);
        if (constant is not { } number || number <= 0.0)
        {
            return null;
        }

        if (variable == 1)
        {
            return (number < 1.0, number != 1.0, false);
        }

        return number == 1.0 ? null : (number > 1.0, true, false);
    }

    private static double? Number(ScalarOp argument, ColRefTable colRefs) =>
        IntrinsicEvaluator.ToNumber(IntrinsicEvaluator.Constant(argument, colRefs)) is { } number ? (double)number : null;

    private static bool IsLarge(ScalarOp expression, ColRefTable colRefs) =>
        ScalarTypeBinder.InferType(expression, colRefs) is { IsMax: true };

    private static bool KeepsStringValues(ScaIntrinsic function) =>
        function.FunctionName.ToUpperInvariant() is "UPPER" or "LOWER" or "RTRIM";

    private static bool IsShortString(SqlType type) =>
        !type.IsMax && type.Category is SqlTypeCategory.Char or SqlTypeCategory.VarChar or SqlTypeCategory.NChar or SqlTypeCategory.NVarChar;

    private static bool IgnoresCase(SqlType type)
    {
        var name = type.Collation?.Name ?? BindCollations.DefaultServerCollation;
        return name.Contains("_CI", StringComparison.OrdinalIgnoreCase) && !name.Contains("_BIN", StringComparison.OrdinalIgnoreCase);
    }
}
