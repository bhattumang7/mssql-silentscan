using SilentScan.Core.Rules;

namespace SilentScan.Core.Optimizer.Ir;

public readonly record struct AlgTypeInfo(TypeInfo Type, byte ConversionFlags, byte CharacterFlag);

public readonly record struct ConversionTargetOptions(
    bool AllowCompileTimeRaise,
    byte PrecisionOverride,
    bool KeepTrailingPadding,
    bool UnlimitedLength,
    uint CollationOverride)
{
    public bool NamesTableColumn { get; init; }
}

public interface IConversionTargetEnvironment : IImplicitConversionEnvironment, ISafeConversionEnvironment, IAnsiPaddingSetting
{
    int DefaultCollationWord { get; }
}

public readonly record struct ConversionTargetResult(bool Succeeded, AlgTypeInfo Type, int ErrorNumber = 0, TypeInfo Target = default);

public static class ConversionTargetType
{
    public const uint NoCollationOverride = uint.MaxValue;

    private const byte NumericDefaultFlag = 1;

    private const byte ConvertedFlag = 2;

    private const byte UnlimitedFlag = 4;

    private const byte ClearedOnEntry = 0xfc;

    private const byte NotNullBit = 1;

    private const ushort UnlimitedHeldLength = 0x1f40;

    private const int FallbackScale = 7;

    private const int DateTimeScale = 3;

    public static ConversionTargetResult Convert(AlgTypeInfo self, byte target, ConversionTargetOptions options, IConversionTargetEnvironment environment)
    {
        var source = self.Type;
        self = self with { ConversionFlags = (byte)(self.ConversionFlags & ClearedOnEntry) };
        if (TypesCompatible(source.Xvt, target) && !(options.UnlimitedLength && HeldStringLength.IsUnlimitedStringOrBinary(source)))
        {
            return new ConversionTargetResult(true, self);
        }

        var fake = StandInType(target, source);
        var check = ImplicitConversionCheck.Check(self.Type, fake, options.AllowCompileTimeRaise, false, new OperandView(environment, options.NamesTableColumn));
        if (!check.Allowed)
        {
            return new ConversionTargetResult(false, self, check.ErrorNumber, fake);
        }

        var nullable = (self.Type.Flags & NotNullBit) == 0;
        self = Build(self, source, target, nullable, options, environment);
        return new ConversionTargetResult(true, Finish(self, source, environment));
    }

    public static bool TypesCompatible(byte source, byte target)
    {
        if (source == target)
        {
            return true;
        }

        var ordinal = new TypeInfo(source, 0, 0, 0, 0, 0).Ordinal;
        return target switch
        {
            TdsTypeCode.Numeric => ordinal is ConversionTables.Decimal or ConversionTables.Numeric,
            TdsTypeCode.Binary => ordinal is ConversionTables.Binary or ConversionTables.VarBinary,
            TdsTypeCode.SqlChar => ordinal is ConversionTables.Char or ConversionTables.VarChar,
            TdsTypeCode.NChar => ordinal is null || ordinal is ConversionTables.NChar or ConversionTables.NVarChar,
            _ => false,
        };
    }

    public static TypeInfo StandInType(byte target, TypeInfo source)
    {
        if (target == TdsTypeCode.UserDefined)
        {
            return source;
        }

        var probe = new TypeInfo(target, 0, 0, 0, 0, 0);
        var ordinal = probe.Ordinal ?? throw new ArgumentOutOfRangeException(nameof(target));
        var isStringPath = ordinal is ConversionTables.NChar or ConversionTables.NVarChar or ConversionTables.NText
            or ConversionTables.Char or ConversionTables.VarChar or ConversionTables.Text;
        if (!isStringPath)
        {
            return TypeInfoConstruction.Init(target);
        }

        var stringType = TypeInfoConstruction.Init(target) with { Length = 1 };
        var isCharacter = TypeInfoConstruction.IsCharacterOrEncryptedCharacter(stringType);
        return isCharacter ? stringType with { CollationWord = StandInCollation } : stringType;
    }

    private const int StandInCollation = 0x1008;

    private static AlgTypeInfo Build(AlgTypeInfo self, TypeInfo source, byte target, bool nullable, ConversionTargetOptions options, IConversionTargetEnvironment environment)
    {
        var ordinal = new TypeInfo(target, 0, 0, 0, 0, 0).Ordinal ?? throw new ArgumentOutOfRangeException(nameof(target));
        if (ordinal is ConversionTables.Decimal or ConversionTables.Numeric)
        {
            return BuildNumeric(self, source, target, nullable, options);
        }

        if (target is TdsTypeCode.Text or TdsTypeCode.NText)
        {
            return BuildLargeText(self, source, target, nullable, options, environment);
        }

        if (IsCharacterTarget(ordinal))
        {
            return BuildCharacter(self, source, target, options, environment);
        }

        if (ordinal is ConversionTables.Binary or ConversionTables.VarBinary)
        {
            return BuildBinary(self, source, target, nullable, options, environment);
        }

        if (target == TdsTypeCode.UserDefined)
        {
            return self;
        }

        if (target is TdsTypeCode.Time or TdsTypeCode.DateTime2 or TdsTypeCode.DateTimeOffset)
        {
            var scale = ScaleOfTimeSource(source);
            return self with { Type = TypeInfoConstruction.CreateWithTimeScale(target, nullable, (byte)scale) };
        }

        return self with { Type = TypeInfoConstruction.Create(target, nullable) };
    }

    private static AlgTypeInfo BuildNumeric(AlgTypeInfo self, TypeInfo source, byte target, bool nullable, ConversionTargetOptions options)
    {
        var current = self.Type;
        switch (source.Xvt)
        {
            case TdsTypeCode.TinyInt or TdsTypeCode.SmallInt or TdsTypeCode.SqlInt:
                var precision = options.PrecisionOverride != 0 ? options.PrecisionOverride : (byte)SafeConversion.Precision(current);
                return self with { Type = TypeInfoConstruction.CreateWithPrecision(target, nullable, precision, 0) };
            case TdsTypeCode.SmallDateTime or TdsTypeCode.Money or TdsTypeCode.DateTime or TdsTypeCode.SmallMoney or TdsTypeCode.BigInt:
                var scale = (byte)SafeConversion.Scale(current);
                return self with { Type = TypeInfoConstruction.CreateWithPrecision(target, nullable, (byte)SafeConversion.Precision(current), scale) };
            default:
                return self with
                {
                    Type = TypeInfoConstruction.Create(target, nullable),
                    ConversionFlags = (byte)(self.ConversionFlags | NumericDefaultFlag),
                };
        }
    }

    private static AlgTypeInfo BuildLargeText(AlgTypeInfo self, TypeInfo source, byte target, bool nullable, ConversionTargetOptions options, IConversionTargetEnvironment environment)
    {
        var built = TypeInfoConstruction.CreateWithCollation(target, nullable, environment.DefaultCollationWord);
        if (options.CollationOverride != NoCollationOverride && TypeInfoConstruction.IsCharacterOrEncryptedCharacter(built))
        {
            built = built with { CollationWord = (int)options.CollationOverride };
        }

        if (!TypeInfoConstruction.IsCharacterOrEncryptedCharacter(source))
        {
            return self with { Type = built, CharacterFlag = 1 };
        }

        return self with { Type = TypeInfoConstruction.IsCharacterOrEncryptedCharacter(built) ? built with { CollationWord = source.CollationWord } : built };
    }

    private static AlgTypeInfo BuildCharacter(AlgTypeInfo self, TypeInfo source, byte target, ConversionTargetOptions options, IConversionTargetEnvironment environment)
    {
        var built = TypeInfoConstruction.Init(target);
        if ((self.Type.Flags & NotNullBit) != 0)
        {
            built = built with { Flags = (byte)(built.Flags | NotNullBit) };
        }

        if (HasStringCollation(built.Xvt))
        {
            built = built with { CollationWord = environment.DefaultCollationWord };
        }

        var current = self with { Type = built };
        if (options.CollationOverride != NoCollationOverride && TypeInfoConstruction.IsCharacterOrEncryptedCharacter(built))
        {
            current = current with { Type = built with { CollationWord = (int)options.CollationOverride } };
        }

        if (!options.KeepTrailingPadding)
        {
            current = current with { Type = TrimFlagRules.SetNoTrimOn(current.Type) };
        }

        if (TypeInfoConstruction.IsCharacterOrEncryptedCharacter(source))
        {
            if (TypeInfoConstruction.IsCharacterOrEncryptedCharacter(current.Type))
            {
                current = current with { Type = current.Type with { CollationWord = source.CollationWord } };
            }
        }
        else
        {
            current = current with { CharacterFlag = 1 };
        }

        return SetHeldLengthAndTrimming(current, source, options, environment, trimBeforeLength: false);
    }

    private static AlgTypeInfo BuildBinary(AlgTypeInfo self, TypeInfo source, byte target, bool nullable, ConversionTargetOptions options, IConversionTargetEnvironment environment)
    {
        var current = self with { Type = TypeInfoConstruction.Create(target, nullable) };
        if (!options.KeepTrailingPadding)
        {
            current = current with { Type = TrimFlagRules.SetNoTrimOn(current.Type) };
        }

        return SetHeldLengthAndTrimming(current, source, options, environment, trimBeforeLength: true);
    }

    private static AlgTypeInfo SetHeldLengthAndTrimming(AlgTypeInfo current, TypeInfo source, ConversionTargetOptions options, IConversionTargetEnvironment environment, bool trimBeforeLength)
    {
        if (trimBeforeLength)
        {
            current = current with { Type = TrimFlagRules.SetAnsiTrimming(current.Type, source, environment.AnsiPaddingOn) };
        }

        if (options.UnlimitedLength)
        {
            current = current with { ConversionFlags = (byte)(current.ConversionFlags | UnlimitedFlag) };
            if (HeldStringLength.IsUnlimitedStringOrBinary(source))
            {
                current = current with { Type = HeldStringLength.SetLength(current.Type, UnlimitedHeldLength) };
                return trimBeforeLength ? current : TrimAfterLength(current, source, environment);
            }
        }

        current = current with { Type = HeldStringLength.Fit(current.Type, source) };
        return trimBeforeLength ? current : TrimAfterLength(current, source, environment);
    }

    private static AlgTypeInfo TrimAfterLength(AlgTypeInfo current, TypeInfo source, IConversionTargetEnvironment environment) =>
        current with { Type = TrimFlagRules.SetAnsiTrimming(current.Type, source, environment.AnsiPaddingOn) };

    private static AlgTypeInfo Finish(AlgTypeInfo self, TypeInfo source, IConversionTargetEnvironment environment)
    {
        var characterFlag = TypeInfoConstruction.IsCharacterOrEncryptedCharacter(self.Type) ? self.CharacterFlag : (byte)0;
        var type = self.Type;
        if (!CastRequirements.ConvertsWithoutError(source, type, environment))
        {
            type = type with { Flags = (byte)(type.Flags & ~NotNullBit) };
        }

        return new AlgTypeInfo(type, (byte)(self.ConversionFlags | ConvertedFlag), characterFlag);
    }

    private static int ScaleOfTimeSource(TypeInfo source)
    {
        if (source.Xvt == TdsTypeCode.SmallDateTime)
        {
            return 0;
        }

        if (source.Xvt == TdsTypeCode.DateTime)
        {
            return DateTimeScale;
        }

        return source.Xvt is TdsTypeCode.Time or TdsTypeCode.DateTime2 or TdsTypeCode.DateTimeOffset ? source.Scale : FallbackScale;
    }

    private static bool IsCharacterTarget(int ordinal) =>
        ordinal is ConversionTables.NChar or ConversionTables.NVarChar or ConversionTables.NText
            or ConversionTables.Char or ConversionTables.VarChar or ConversionTables.Text;

    private static bool HasStringCollation(byte xvt) =>
        xvt is TdsTypeCode.SqlChar or TdsTypeCode.NChar or TdsTypeCode.VarChar or TdsTypeCode.NVarChar or TdsTypeCode.Text or TdsTypeCode.NText;

    private sealed class OperandView(IImplicitConversionEnvironment inner, bool namesTableColumn) : IImplicitConversionEnvironment
    {
        public bool ConsultsEncryptionChange => false;

        public bool HasBindEnvironment => false;

        public bool HasExpression => true;

        public bool ExpressionNamesSimpleColumn => namesTableColumn;

        public bool AreUdtsEquivalent(TypeInfo source, TypeInfo target) => inner.AreUdtsEquivalent(source, target);

        public int VectorDimensionCapacity(TypeInfo vector) => inner.VectorDimensionCapacity(vector);

        public int CodePageOfCollation(int collationWord) => inner.CodePageOfCollation(collationWord);

        public bool CanCollateNonNChar(int collationWord) => inner.CanCollateNonNChar(collationWord);

        public bool IsCodePageSupported(int codePage) => inner.IsCodePageSupported(codePage);

        public bool IsLegacyLobTargetEligible(TypeInfo target) => inner.IsLegacyLobTargetEligible(target);
    }
}
