using System.Globalization;
using Microsoft.SqlServer.TransactSql.ScriptDom;

namespace SilentScan.Core.TypeInference;

public readonly record struct StuffRange(int? Start, int? Length, bool IsConstantStart, bool IsConstantLength);

public static class DerivedResultFunctionTypes
{
    private const string DateTime2FromParts = "DATETIME2FROMPARTS";
    private const string DateTimeOffsetFromParts = "DATETIMEOFFSETFROMPARTS";

    private const int NonUnicodeCap = 8000;
    private const int UnicodeCap = 4000;
    private const int DefaultStrLength = 10;
    private const int MaxFractionalScale = 7;

    private static readonly HashSet<string> ValueOfFirstArgument = new(StringComparer.OrdinalIgnoreCase)
    {
        "LAG", "LEAD", "FIRST_VALUE", "LAST_VALUE", "VECTOR_NORMALIZE",
    };

    private static readonly HashSet<string> OrderedSetDistributionFunctions = new(StringComparer.OrdinalIgnoreCase)
    {
        "PERCENTILE_DISC", "APPROX_PERCENTILE_DISC",
    };

    private static readonly Dictionary<string, int> FromPartsWithPrecision = new(StringComparer.OrdinalIgnoreCase)
    {
        [DateTime2FromParts] = 8,
        [DateTimeOffsetFromParts] = 10,
        ["TIMEFROMPARTS"] = 5,
    };

    private static readonly HashSet<string> BoundedComparisonFunctions = new(StringComparer.OrdinalIgnoreCase)
    {
        "GREATEST", "LEAST",
    };

    private static readonly HashSet<string> Utf8CaseMapping = new(StringComparer.OrdinalIgnoreCase)
    {
        "UPPER", "LOWER",
    };

    private static readonly HashSet<string> Names = new(StringComparer.OrdinalIgnoreCase)
    {
        "LAG", "LEAD", "FIRST_VALUE", "LAST_VALUE", "GREATEST", "LEAST", "STR", "SPACE", "REPLICATE", "CONCAT", "CONCAT_WS", "JSON_QUERY", "JSON_MODIFY", "JSON_VALUE", "SOUNDEX", "DATETRUNC", "DATE_BUCKET",
        "REGEXP_REPLACE", "REGEXP_SUBSTR", "UNISTR", "TERTIARY_WEIGHTS", "BASE64_ENCODE", "BASE64_DECODE",
        "LEFT_SHIFT", "RIGHT_SHIFT", "SET_BIT",
        DateTime2FromParts, DateTimeOffsetFromParts, "TIMEFROMPARTS",
    };

    public static bool IsDerived(string functionName) => Names.Contains(functionName);

    public static IReadOnlyCollection<string> FunctionNames => Names;

    public static bool IsValueOfFirstArgument(string functionName) => ValueOfFirstArgument.Contains(functionName);

    public static bool IsBoundedComparison(string functionName) => BoundedComparisonFunctions.Contains(functionName);

    public static bool IsChoice(string functionName) => string.Equals(functionName, "CHOOSE", StringComparison.OrdinalIgnoreCase);

    public static bool IsOrderedSetDistribution(string functionName) => OrderedSetDistributionFunctions.Contains(functionName);

    public static SqlType? BoundComparisonResult(SqlType? combined) => combined switch
    {
        { IsMax: true, IsStringFamily: true } => combined with { IsMax = false, Length = combined.IsUnicodeString ? UnicodeCap : NonUnicodeCap },
        { IsMax: true, IsBinaryFamily: true } => combined with { IsMax = false, Length = NonUnicodeCap },
        { IsLegacyLob: true } => null,
        _ => combined,
    };

    public static SqlType? Resolve(string functionName, IList<ScalarExpression> parameters, Func<ScalarExpression, SqlType?> resolve) =>
        functionName.ToUpperInvariant() switch
        {
            "STR" => ResolveStr(parameters),
            "SPACE" when parameters.Count == 1 => FixedOrClampedVarChar(parameters[0]),
            "REPLICATE" when parameters.Count == 2 => ResolveReplicate(resolve(parameters[0]), parameters[1]),
            "CONCAT" when parameters.Count >= 2 => ResolveConcat([.. parameters.Select(p => ResolveConcatArg(p, resolve))], rawSeparator: null),
            "CONCAT_WS" when parameters.Count >= 3 => ResolveConcat([.. parameters.Skip(1).Select(p => ResolveConcatArg(p, resolve))], ResolveConcatArg(parameters[0], resolve)),
            "JSON_QUERY" when parameters.Count >= 1 => JsonQueryType(resolve(parameters[0])),
            "JSON_MODIFY" when parameters.Count >= 1 => JsonModifyType(resolve(parameters[0])),
            "JSON_VALUE" when parameters.Count >= 1 => JsonValueType(resolve(parameters[0])),
            "SOUNDEX" when parameters.Count == 1 => SoundexType(resolve(parameters[0])),
            "DATETRUNC" when parameters.Count == 2 => DateTruncated(resolve(parameters[1])),
            "DATE_BUCKET" when parameters.Count >= 3 => DateBucketType(
                resolve(parameters[2]),
                parameters.Count >= 4 ? resolve(parameters[3]) : null),
            "REGEXP_REPLACE" when parameters.Count >= 1 => ResolveRegexpReplace(parameters, resolve),
            "REGEXP_SUBSTR" or "UNISTR" when parameters.Count >= 1 => DemotedStringType(resolve(parameters[0])),
            "TERTIARY_WEIGHTS" when parameters.Count == 1 => TertiaryWeightsType(resolve(parameters[0])),
            "BASE64_ENCODE" when parameters.Count >= 1 => Base64EncodedType(resolve(parameters[0])),
            "BASE64_DECODE" when parameters.Count == 1 => Base64DecodedType(resolve(parameters[0])),
            "LEFT_SHIFT" or "RIGHT_SHIFT" or "SET_BIT" when parameters.Count >= 1 => BitwiseBinaryCap(resolve(parameters[0])),
            DateTime2FromParts or DateTimeOffsetFromParts or "TIMEFROMPARTS" => ResolveFromParts(functionName, parameters),
            _ => null,
        };

    public static SqlType? NarrowToLiteralLength(string functionName, IList<ScalarExpression> parameters, SqlType? argument, SqlType? result)
    {
        var lengthIndex = functionName.ToUpperInvariant() switch
        {
            "LEFT" or "RIGHT" => 1,
            "SUBSTRING" => 2,
            _ => -1,
        };
        if (lengthIndex < 0 || parameters.Count <= lengthIndex)
        {
            return result;
        }

        var requested = parameters[lengthIndex];
        return NarrowToLiteralLength(functionName, NonNegativeIntegerLiteral(requested), IsConstant(requested), argument, result);
    }

    internal static SqlType? NarrowToLiteralLength(
        string functionName, int? requestedLength, bool isConstantLength, SqlType? argument, SqlType? result)
    {
        var lengthIndex = functionName.ToUpperInvariant() switch
        {
            "LEFT" or "RIGHT" => 1,
            "SUBSTRING" => 2,
            _ => -1,
        };
        if (lengthIndex == 1 && IsIntegerCategory(argument)
            && requestedLength is { } count && AsConcatenatedText(argument) is { Length: { } width })
        {
            return TextOfWidth(Math.Max(1, Math.Min(count, width)));
        }

        if (lengthIndex < 0
            || result is not { IsMax: false }
            || (!result.IsStringFamily && !(result.IsBinaryFamily && lengthIndex == 2)))
        {
            return result;
        }

        if (argument is { IsLegacyLob: true } && (argument.IsStringFamily || (argument.IsBinaryFamily && lengthIndex == 2)))
        {
            var lobCap = argument.IsUnicodeString ? UnicodeCap : NonUnicodeCap;
            var characterCategory = argument.IsUnicodeString ? SqlTypeCategory.NVarChar : SqlTypeCategory.VarChar;
            var lobCategory = argument.IsBinaryFamily ? SqlTypeCategory.VarBinary : characterCategory;
            return new SqlType(
                lobCategory,
                Length: requestedLength is { } chars ? ScaledSliceLength(chars, argument, lobCap) : lobCap,
                Collation: result.Collation);
        }

        if (argument is not { IsMax: false, Length: { } argumentLength })
        {
            return result;
        }

        if (requestedLength is { } characters)
        {
            return result with { Length = ScaledSliceLength(characters, argument, argumentLength), LengthKnown = true };
        }

        return isConstantLength ? result : result with { Length = argumentLength, LengthKnown = true };
    }

    public static SqlType? ResolveStuffLength(
        string functionName, IList<ScalarExpression> parameters, SqlType? arg0, SqlType? arg3, SqlType? result)
    {
        if (!string.Equals(functionName, "STUFF", StringComparison.OrdinalIgnoreCase) || parameters.Count < 4)
        {
            return result;
        }

        return ResolveStuffLength(
            functionName,
            new StuffRange(SignedIntegerLiteral(parameters[1]), SignedIntegerLiteral(parameters[2]), IsConstant(parameters[1]), IsConstant(parameters[2])),
            arg0,
            arg3,
            result);
    }

    internal static SqlType? ResolveStuffLength(
        string functionName,
        StuffRange range,
        SqlType? arg0,
        SqlType? arg3,
        SqlType? result)
    {
        var (start, length, isConstantStart, isConstantLength) = range;

        if (!string.Equals(functionName, "STUFF", StringComparison.OrdinalIgnoreCase)
            || result is null
            || arg0 is null)
        {
            return result;
        }

        if (arg0.IsMax || arg3 is { IsMax: true })
        {
            return result with { IsMax = true, Length = null, LengthKnown = true };
        }

        if (!result.IsStringFamily && !result.IsBinaryFamily)
        {
            return result;
        }

        var cap = result.IsUnicodeString ? UnicodeCap : NonUnicodeCap;
        if (isConstantStart
            && isConstantLength
            && start is > 0
            && length is >= 0
            && arg0.Length is { } len0
            && arg3?.Length is { } len3
            && start.Value <= len0)
        {
            var deleted = Math.Min(len0 - (start.Value - 1), length.Value);
            var exact = Math.Min(cap, Math.Max(1, len0 - deleted + len3));
            return result with { Length = exact, LengthKnown = true };
        }

        return result with { Length = cap, LengthKnown = true };
    }

    public static SqlType? AdjustCaseMapping(string functionName, SqlType? result) =>
        Utf8CaseMapping.Contains(functionName)
        && result is { IsNonUnicodeString: true, IsMax: false, IsLegacyLob: false, Length: { } length, Collation: { } collation }
        && collation.NonUnicodeSliceOrCaseFactor is > 1 and var factor
            ? result with { Category = SqlTypeCategory.VarChar, Length = Math.Min(length * factor, NonUnicodeCap) }
            : result;

    private static int ScaledSliceLength(int characters, SqlType argument, int maxLength)
    {
        if (characters == 0)
        {
            return 1;
        }

        var factor = 1;
        if (!argument.IsBinaryFamily && argument.Collation is { } collation)
        {
            factor = argument.IsUnicodeString ? collation.UnicodeSliceFactor : collation.NonUnicodeSliceOrCaseFactor;
        }
        return (int)Math.Min((long)characters * factor, maxLength);
    }

    private static SqlType? CappedString(SqlType? value) => value switch
    {
        { IsStringFamily: false } or { IsLegacyLob: true } or null => null,
        { IsMax: true } => value,
        _ => value with { Length = value.IsUnicodeString ? UnicodeCap : NonUnicodeCap, LengthKnown = true },
    };

    private static SqlType? JsonQueryType(SqlType? input) => input switch
    {
        { Category: SqlTypeCategory.Json } json => json,
        { IsStringFamily: true } text => new SqlType(SqlTypeCategory.NVarChar, Length: text.IsMax ? null : UnicodeCap, IsMax: text.IsMax, Collation: text.Collation),
        _ => null,
    };

    private static SqlType JsonModifyType(SqlType? input) =>
        input is { Category: SqlTypeCategory.Json } modified
            ? modified
            : new SqlType(SqlTypeCategory.NVarChar, IsMax: true, Collation: StringCollationOf(input));

    private static Collation? StringCollationOf(SqlType? input) => input is { IsStringFamily: true } text ? text.Collation : null;

    private static SqlType JsonValueType(SqlType? input) =>
        new(SqlTypeCategory.NVarChar, Length: UnicodeCap, Collation: input is { IsStringFamily: true } text ? text.Collation : null);

    private static SqlType SoundexType(SqlType? input) =>
        new(SqlTypeCategory.VarChar, Length: 5, Collation: input is { IsStringFamily: true } text ? text.Collation : null);

    private static SqlType? DateBucketType(SqlType? input, SqlType? origin = null)
    {
        if (input is not { IsDateTimeFamily: true } bucketed)
        {
            return null;
        }

        if (bucketed.Scale is { } dateScale && origin is { IsDateTimeFamily: true, Scale: { } originScale } && originScale > dateScale)
        {
            return bucketed with { Scale = originScale };
        }

        return bucketed;
    }

    private static SqlType? DemotedStringType(SqlType? input) =>
        input is { IsStringFamily: true, IsLegacyLob: false } value ? BuiltinFunctionTypeResolver.DemoteFixedWidthCategory(value) : null;

    private static SqlType? TertiaryWeightsType(SqlType? input)
    {
        if (input is not { IsNonUnicodeString: true, IsLegacyLob: false } source)
        {
            return null;
        }

        int? length = source.Length is { } chars ? Math.Min(chars * 2, NonUnicodeCap) : null;
        return Binary(source, length);
    }

    private const int Base64MaxBytesForNonMax = 6000;

    private static SqlType? Base64EncodedType(SqlType? input)
    {
        if (input is not { IsBinaryFamily: true } source)
        {
            return null;
        }

        var isMax = source.IsMax || source.Length > Base64MaxBytesForNonMax;
        return new SqlType(SqlTypeCategory.VarChar, Length: isMax ? null : NonUnicodeCap, IsMax: isMax);
    }

    private static SqlType? Base64DecodedType(SqlType? input) =>
        input is { IsNonUnicodeString: true, IsLegacyLob: false } decoded ? Binary(decoded, NonUnicodeCap) : null;

    private static SqlType Binary(SqlType source, int? length) =>
        source.IsMax
            ? new SqlType(SqlTypeCategory.VarBinary, IsMax: true)
            : new SqlType(SqlTypeCategory.VarBinary, Length: length, LengthKnown: length is not null);

    private static SqlType? ResolveFromParts(string functionName, IList<ScalarExpression> parameters)
    {
        var expected = FromPartsWithPrecision[functionName];
        if (parameters.Count != expected
            || parameters[expected - 1] is not IntegerLiteral literal
            || !int.TryParse(literal.Value, NumberStyles.None, CultureInfo.InvariantCulture, out var scale)
            || scale > MaxFractionalScale)
        {
            return null;
        }

        var category = functionName.ToUpperInvariant() switch
        {
            DateTime2FromParts => SqlTypeCategory.DateTime2,
            DateTimeOffsetFromParts => SqlTypeCategory.DateTimeOffset,
            _ => SqlTypeCategory.Time,
        };
        return new SqlType(category, Scale: scale);
    }

    private static SqlType? DateTruncated(SqlType? argument) => argument switch
    {
        { IsDateTimeFamily: true } => argument,
        { IsStringFamily: true } => new SqlType(SqlTypeCategory.DateTime2, Scale: 7),
        _ => null,
    };

    private static SqlType ResolveStr(IList<ScalarExpression> parameters) =>
        parameters.Count == 1
            ? new SqlType(SqlTypeCategory.VarChar, Length: DefaultStrLength)
            : FixedOrClampedVarChar(parameters[1]);

    private static SqlType FixedOrClampedVarChar(ScalarExpression lengthExpression) =>
        SignedIntegerLiteral(lengthExpression) is { } length
            ? new SqlType(SqlTypeCategory.VarChar, Length: Math.Clamp(length, 1, NonUnicodeCap))
            : new SqlType(SqlTypeCategory.VarChar, Length: NonUnicodeCap);

    private static SqlType? ResolveReplicate(SqlType? value, ScalarExpression count)
    {
        if (value is not { IsStringFamily: true, IsLegacyLob: false })
        {
            return null;
        }

        var category = value.IsUnicodeString ? SqlTypeCategory.NVarChar : SqlTypeCategory.VarChar;
        if (value.IsMax)
        {
            return new SqlType(category, IsMax: true, Collation: value.Collation);
        }

        var cap = value.IsUnicodeString ? UnicodeCap : NonUnicodeCap;
        if (SignedIntegerLiteral(count) is not { } times)
        {
            return new SqlType(category, Length: cap, Collation: value.Collation);
        }

        if (times < 1 || value.Length == 0)
        {
            return new SqlType(category, Length: value.IsUnicodeString ? 1 : 2, Collation: value.Collation);
        }

        return value.Length is { } length
            ? new SqlType(category, Length: (int)Math.Min((long)length * times, cap), Collation: value.Collation)
            : new SqlType(category, LengthKnown: false, Collation: value.Collation);
    }

    internal static SqlType? AsConcatenatedText(SqlType? part) => part is null or { IsStringFamily: true }
        ? part
        : part.Category switch
        {
            SqlTypeCategory.TinyInt => TextOfWidth(4),
            SqlTypeCategory.SmallInt => TextOfWidth(6),
            SqlTypeCategory.Int => TextOfWidth(12),
            SqlTypeCategory.BigInt => TextOfWidth(24),
            SqlTypeCategory.Bit => TextOfWidth(1),
            SqlTypeCategory.Decimal => TextOfWidth(41),
            SqlTypeCategory.Money or SqlTypeCategory.SmallMoney => TextOfWidth(40),
            SqlTypeCategory.Float or SqlTypeCategory.Real => TextOfWidth(23),
            SqlTypeCategory.Date or SqlTypeCategory.Time or SqlTypeCategory.DateTime or SqlTypeCategory.SmallDateTime
                or SqlTypeCategory.DateTime2 or SqlTypeCategory.DateTimeOffset or SqlTypeCategory.UniqueIdentifier => TextOfWidth(40),
            SqlTypeCategory.Binary or SqlTypeCategory.VarBinary => new SqlType(
                SqlTypeCategory.VarChar, Length: part.Length, IsMax: part.IsMax, LengthKnown: part.LengthKnown),
            _ => null,
        };

    private static SqlType? ResolveConcatArg(ScalarExpression arg, Func<ScalarExpression, SqlType?> resolve) =>
        arg is NullLiteral ? new SqlType(SqlTypeCategory.VarChar, Length: 0) : resolve(arg);

    private static SqlType? ResolveRegexpReplace(IList<ScalarExpression> parameters, Func<ScalarExpression, SqlType?> resolve)
    {
        var baseResult = CappedString(resolve(parameters[0]));
        if (baseResult is not null && parameters.Count >= 3 && resolve(parameters[2]) is { IsMax: true })
        {
            return baseResult with { IsMax = true, Length = null };
        }

        return baseResult;
    }

    private static SqlType TextOfWidth(int characters) => new(SqlTypeCategory.VarChar, Length: characters);

    private static SqlType? AsPartOfText(SqlType? part, bool unicode) =>
        unicode && part is { IsBinaryFamily: true, IsMax: false, Length: { } bytes }
            ? TextOfWidth((bytes + 1) / 2)
            : AsConcatenatedText(part);

    internal static SqlType? ResolveConcat(IReadOnlyList<SqlType?> rawParts, SqlType? rawSeparator)
    {
        var holdsUnicode = rawSeparator is { IsUnicodeString: true } || rawParts.Any(p => p is { IsUnicodeString: true });
        IReadOnlyList<SqlType?> parts = [.. rawParts.Select(p => AsPartOfText(p, holdsUnicode))];
        var separator = AsPartOfText(rawSeparator, holdsUnicode);
        if (parts.Any(p => p is not { IsStringFamily: true })
            || separator is not null and not { IsStringFamily: true })
        {
            return null;
        }

        var all = separator is null ? parts : [.. parts, separator];
        var unicode = all.Any(p => p!.IsUnicodeString);
        Collation? collation = null;
        foreach (var part in all)
        {
            if (ExpressionTypeInferencer.IsAmbiguousCollationConflict(collation, part!.Collation, unicode))
            {
                return null;
            }

            collation = ExpressionTypeInferencer.DominantCollation(collation, part.Collation);
        }

        var category = unicode ? SqlTypeCategory.NVarChar : SqlTypeCategory.VarChar;
        if (all.Any(p => p!.IsMax || p.IsLegacyLob))
        {
            return new SqlType(category, Collation: collation, IsMax: true);
        }

        if (all.Any(p => p!.Length is null))
        {
            return new SqlType(category, Collation: collation, LengthKnown: false);
        }

        var total = parts.Sum(p => (long)p!.Length!.Value) + (separator is null ? 0 : (long)separator.Length!.Value * (parts.Count - 1));
        return new SqlType(category, Length: (int)Math.Min(total, unicode ? UnicodeCap : NonUnicodeCap), Collation: collation);
    }

    private static SqlType? BitwiseBinaryCap(SqlType? argument) =>
        argument is { IsBinaryFamily: true, IsMax: true }
            ? argument with { IsMax = false, Length = NonUnicodeCap }
            : argument;

    private static bool IsIntegerCategory(SqlType? type) =>
        type?.Category is SqlTypeCategory.TinyInt or SqlTypeCategory.SmallInt or SqlTypeCategory.Int or SqlTypeCategory.BigInt;

    private static bool IsConstant(ScalarExpression expression) => expression switch
    {
        Literal => true,
        UnaryExpression unary => IsConstant(unary.Expression),
        ParenthesisExpression parenthesis => IsConstant(parenthesis.Expression),
        _ => false,
    };

    private static int? NonNegativeIntegerLiteral(ScalarExpression expression) =>
        SignedIntegerLiteral(expression) is >= 0 and var value ? value : null;

    private static int? SignedIntegerLiteral(ScalarExpression expression) => expression switch
    {
        ParenthesisExpression parenthesized => SignedIntegerLiteral(parenthesized.Expression),
        UnaryExpression { UnaryExpressionType: UnaryExpressionType.Negative } negated => -SignedIntegerLiteral(negated.Expression),
        UnaryExpression { UnaryExpressionType: UnaryExpressionType.Positive } positive => SignedIntegerLiteral(positive.Expression),
        IntegerLiteral literal when int.TryParse(literal.Value, NumberStyles.None, CultureInfo.InvariantCulture, out var value) => value,
        _ => null,
    };
}
