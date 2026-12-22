using SilentScan.Core.Catalog;
using SilentScan.Core.Optimizer.Ir;
using SilentScan.Core.TypeInference;

namespace SilentScan.Core.Rules;

public readonly record struct EncryptedColumnOutcome(Verdict Verdict, int? EngineError, string? UnknownReason);

public static class EncryptedColumnVerdict
{
    private const ushort MaxLength = 0xffff;

    private const string DefaultCollation = "Latin1_General_BIN2";

    private const string UnmodelledOperand = "encrypted-column-operand-not-modelled";

    private const string UnmodelledType = "encrypted-column-type-not-modelled";

    private const string UnmodelledOperator = "encrypted-column-operator-not-modelled";

    public static EncryptedColumnOutcome? Classify(
        ColumnEncryptionType encryption, SqlType? columnType, PredicateOperandKind otherKind, SqlType? otherType, string? operatorText)
    {
        if (encryption == ColumnEncryptionType.None)
        {
            return null;
        }

        if (otherKind != PredicateOperandKind.Variable)
        {
            return new EncryptedColumnOutcome(Verdict.Unknown, null, UnmodelledOperand);
        }

        if (ComparisonKindOf(operatorText) is not { } kind)
        {
            return new EncryptedColumnOutcome(Verdict.Unknown, null, UnmodelledOperator);
        }

        if (columnType is null || otherType is null || ToTypeInfo(columnType) is not { } column || ToTypeInfo(otherType) is not { } variable)
        {
            return new EncryptedColumnOutcome(Verdict.Unknown, null, UnmodelledType);
        }

        if (kind == EncryptionDeduction.Like && !(IsCharacter(column.Xvt) && IsCharacter(variable.Xvt)))
        {
            return new EncryptedColumnOutcome(Verdict.OperandClash, EncryptedComparisonBatch.IncompatibleOperatorTypes, null);
        }

        var encrypted = AsEncryptedColumn(column, encryption);
        var errors = EncryptedComparisonBatch.Check([[new EncryptedComparison(encrypted, variable, kind, false)]], new RuleEnvironment());
        return errors.Count == 0 ? null : new EncryptedColumnOutcome(Verdict.OperandClash, errors[0].Number, null);
    }

    private static bool IsCharacter(byte xvt) => xvt is TdsTypeCode.VarChar or TdsTypeCode.SqlChar or TdsTypeCode.NVarChar or TdsTypeCode.NChar;

    private static int? ComparisonKindOf(string? operatorText) => operatorText?.ToUpperInvariant() switch
    {
        "=" => EncryptionDeduction.Equal,
        "<>" or "!=" => EncryptionDeduction.NotEqual,
        "<" => EncryptionDeduction.Less,
        "<=" => EncryptionDeduction.LessOrEqual,
        ">" => EncryptionDeduction.Greater,
        ">=" => EncryptionDeduction.GreaterOrEqual,
        "LIKE" => EncryptionDeduction.Like,
        _ => null,
    };

    private static TypeInfo AsEncryptedColumn(TypeInfo plain, ColumnEncryptionType encryption) =>
        new(TdsTypeCode.VarBinary, 0x12, 0, 0, 0, plain.CollationWord)
        {
            UnencryptedXvt = plain.Xvt,
            EncryptionWord1C = plain.Length,
            EncryptionByte1E = plain.Precision,
            EncryptionByte1F = plain.Scale,
            EncryptionByte1A = (byte)(encryption == ColumnEncryptionType.Deterministic ? 0x10 : 0x20),
            EncryptionWord18 = 1,
            Qword8 = 7,
            Word2 = 3,
        };

    private static TypeInfo? ToTypeInfo(SqlType type)
    {
        var collation = 0;
        if (type.IsStringFamily && !CollationWords.TryGet(type.Collation?.Name ?? DefaultCollation, out collation))
        {
            collation = 0;
        }

        ushort Characters(int factor) => type.IsMax || type.Length is null ? MaxLength : (ushort)(type.Length.Value * factor);
        byte Precision(int fallback) => (byte)(type.Precision ?? fallback);
        byte Scale() => (byte)(type.Scale ?? 0);
        TypeInfo Fixed(byte xvt, ushort length, byte precision = 0, byte scale = 0) => new(xvt, 0, length, precision, scale, 0);
        TypeInfo Text(byte xvt, ushort length) => new(xvt, 0, length, 0, 0, collation);
        return type.Category switch
        {
            SqlTypeCategory.TinyInt => Fixed(TdsTypeCode.TinyInt, 1),
            SqlTypeCategory.SmallInt => Fixed(TdsTypeCode.SmallInt, 2),
            SqlTypeCategory.Int => Fixed(TdsTypeCode.SqlInt, 4),
            SqlTypeCategory.BigInt => Fixed(TdsTypeCode.BigInt, 8),
            SqlTypeCategory.Bit => Fixed(TdsTypeCode.Bit, 1),
            SqlTypeCategory.Decimal => Fixed(TdsTypeCode.SqlDecimal, 9, Precision(SqlType.DefaultDecimalPrecision), Scale()),
            SqlTypeCategory.Money => Fixed(TdsTypeCode.Money, 8),
            SqlTypeCategory.SmallMoney => Fixed(TdsTypeCode.SmallMoney, 4),
            SqlTypeCategory.Real => Fixed(TdsTypeCode.Real, 4),
            SqlTypeCategory.Float => Fixed(TdsTypeCode.SqlFloat, 8),
            SqlTypeCategory.UniqueIdentifier => Fixed(TdsTypeCode.UniqueIdentifier, 16),
            SqlTypeCategory.Date => Fixed(TdsTypeCode.Date, 3),
            SqlTypeCategory.DateTime => Fixed(TdsTypeCode.DateTime, 8),
            SqlTypeCategory.SmallDateTime => Fixed(TdsTypeCode.SmallDateTime, 4),
            SqlTypeCategory.Time => Fixed(TdsTypeCode.Time, 5, 0, Scale()),
            SqlTypeCategory.DateTime2 => Fixed(TdsTypeCode.DateTime2, 8, 0, Scale()),
            SqlTypeCategory.DateTimeOffset => Fixed(TdsTypeCode.DateTimeOffset, 10, 0, Scale()),
            SqlTypeCategory.Char => Text(TdsTypeCode.SqlChar, Characters(1)),
            SqlTypeCategory.VarChar => Text(TdsTypeCode.VarChar, Characters(1)),
            SqlTypeCategory.NChar => Text(TdsTypeCode.NChar, Characters(2)),
            SqlTypeCategory.NVarChar => Text(TdsTypeCode.NVarChar, Characters(2)),
            SqlTypeCategory.Binary => Fixed(TdsTypeCode.Binary, Characters(1)),
            SqlTypeCategory.VarBinary => Fixed(TdsTypeCode.VarBinary, Characters(1)),
            _ => null,
        };
    }

    private sealed class RuleEnvironment : IComparisonEnvironment
    {
        public bool UsesAlternateCollationRule => false;

        public bool ConsultsEncryptionChange => false;

        public bool HasBindEnvironment => false;

        public bool HasExpression => false;

        public bool ExpressionNamesSimpleColumn => false;

        public bool AreUdtsEquivalent(TypeInfo source, TypeInfo target) => false;

        public int VectorDimensionCapacity(TypeInfo vector) => 0;

        public int CodePageOfCollation(int collationWord) => CollationClassification.CodePageOfCollation(collationWord);

        public bool CanCollateNonNChar(int collationWord) => true;

        public bool IsCodePageSupported(int codePage) => true;

        public bool IsLegacyLobTargetEligible(TypeInfo target) => true;
    }
}

public enum PredicateOperandKind
{
    Other = 0,
    Variable = 1,
    Literal = 2,
    Column = 3,
}
