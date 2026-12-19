using Microsoft.SqlServer.TransactSql.ScriptDom;
using SilentScan.Core.Predicates;
using SilentScan.Core.TypeInference;

namespace SilentScan.Core.Rules;

internal readonly record struct ConcatenationLength(int Length, bool IsUnicode, bool IsMax, int? TruncatedLength, bool DependsOnData = false, bool IsBinary = false)
{
    internal const int NonUnicodeCap = 8000;

    internal const int UnicodeCap = 4000;

    public static ConcatenationLength? Measure(ScalarExpression expression, Func<ScalarExpression, SqlType?> operandType) => expression switch
    {
        ParenthesisExpression parenthesis => Measure(parenthesis.Expression, operandType),
        BinaryExpression { BinaryExpressionType: BinaryExpressionType.Add or BinaryExpressionType.Concat } addition =>
            Combine([addition.FirstExpression, addition.SecondExpression], operandType),
        FunctionCall { CallTarget: null, Parameters.Count: > 1 } call when IsNamed(call, "CONCAT") => Combine(call.Parameters, operandType),
        FunctionCall { CallTarget: null, Parameters.Count: > 2 } call when IsNamed(call, "CONCAT_WS") =>
            Combine([.. call.Parameters.Skip(1), .. Enumerable.Repeat(call.Parameters[0], call.Parameters.Count - 2)], operandType),
        FunctionCall { CallTarget: null, Parameters.Count: 4 } call when IsNamed(call, "STUFF") =>
            Stuffed(call, operandType),
        FunctionCall { CallTarget: null, Parameters: [not Literal and var repeated, var count] } call
            when IsNamed(call, "REPLICATE") && IsRepeatCount(count) =>
            Replicated(repeated, LiteralComparisonFolder.TryFoldToNumeric(count), operandType),
        FunctionCall { CallTarget: null, Parameters: [not Literal and var searched, StringLiteral pattern, StringLiteral replacement] } call
            when IsNamed(call, "REPLACE") && pattern.Value.Length > 0 && (replacement.Value.Length > pattern.Value.Length || pattern.IsNational || replacement.IsNational) =>
            Replaced(searched, pattern.Value.Length, replacement.Value.Length, pattern.IsNational || replacement.IsNational, operandType),
        FunctionCall { CallTarget: null, Parameters: [var count] } call
            when IsNamed(call, "SPACE") && LiteralComparisonFolder.TryFoldToNumeric(count) is (>= 0 and var spaces) =>
            new ConcatenationLength((int)Math.Min(spaces, NonUnicodeCap), false, false, null),
        _ => operandType(expression) is { } type && (type.IsStringFamily || type.Category is SqlTypeCategory.Binary or SqlTypeCategory.VarBinary) && (type.IsMax || type.Length is not null)
            ? new ConcatenationLength(type.Length ?? 0, type.IsUnicodeString, type.IsMax, null, IsBinary: type.Category is SqlTypeCategory.Binary or SqlTypeCategory.VarBinary)
            : null,
    };

    private static bool IsNamed(FunctionCall call, string name) => call.FunctionName.Value.Equals(name, StringComparison.OrdinalIgnoreCase);

    private static ConcatenationLength? Stuffed(FunctionCall call, Func<ScalarExpression, SqlType?> operandType)
    {
        if (Measure(call.Parameters[0], operandType) is not { } source
            || LiteralComparisonFolder.TryFoldToNumeric(call.Parameters[1]) is not (>= 1 and var start)
            || LiteralComparisonFolder.TryFoldToNumeric(call.Parameters[2]) is not (>= 0 and var deleted)
            || !source.IsMax && start > source.Length)
        {
            return null;
        }

        var removed = source.IsMax ? 0 : (int)Math.Min(deleted, source.Length - start + 1);
        return Combine([call.Parameters[0], call.Parameters[3]], operandType, removed);
    }

    private static bool IsRepeatCount(ScalarExpression count) =>
        LiteralComparisonFolder.TryFoldToNumeric(count) is { } times ? times >= 1 : count is not Literal;

    private static ConcatenationLength? Replicated(ScalarExpression repeated, decimal? times, Func<ScalarExpression, SqlType?> operandType)
    {
        if (Measure(repeated, operandType) is not { } part)
        {
            return null;
        }

        var length = (int)Math.Min(part.Length * Math.Truncate(times ?? int.MaxValue), int.MaxValue);
        return Capped(length, part.IsUnicode, part.IsMax, part.TruncatedLength, part.IsBinary) with { DependsOnData = part.DependsOnData || times is null };
    }

    private static ConcatenationLength? Replaced(ScalarExpression searched, int patternLength, int replacementLength, bool promotedToUnicode, Func<ScalarExpression, SqlType?> operandType)
    {
        if (Measure(searched, operandType) is not { } part)
        {
            return null;
        }

        var matches = part.Length / patternLength;
        var grown = replacementLength > patternLength
            ? (int)Math.Min(part.Length + ((long)matches * (replacementLength - patternLength)), int.MaxValue)
            : part.Length;
        return Capped(grown, part.IsUnicode || promotedToUnicode, part.IsMax, part.TruncatedLength, part.IsBinary) with { DependsOnData = true };
    }

    private static ConcatenationLength? Combine(IEnumerable<ScalarExpression> parts, Func<ScalarExpression, SqlType?> operandType, int removed = 0)
    {
        var length = -removed;
        var isUnicode = false;
        var isMax = false;
        var isBinary = false;
        var dependsOnData = false;
        int? truncated = null;
        foreach (var part in parts)
        {
            if (Measure(part, operandType) is not { } measured)
            {
                return null;
            }

            length += measured.Length;
            isUnicode |= measured.IsUnicode;
            isMax |= measured.IsMax;
            isBinary |= measured.IsBinary;
            dependsOnData |= measured.DependsOnData;
            truncated ??= measured.TruncatedLength;
        }

        return Capped(length, isUnicode, isMax, truncated, isBinary) with { DependsOnData = dependsOnData };
    }

    private static ConcatenationLength Capped(int length, bool isUnicode, bool isMax, int? truncated, bool isBinary = false)
    {
        var cap = isUnicode ? UnicodeCap : NonUnicodeCap;
        if (!isMax && length > cap)
        {
            truncated ??= length;
            length = cap;
        }

        return new ConcatenationLength(length, isUnicode, isMax, truncated, IsBinary: isBinary);
    }
}
