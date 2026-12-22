using SilentScan.Core.Rules;

namespace SilentScan.Core.Optimizer.Ir;

public sealed partial class ScalarDerivation
{
    private const int ExplicitConversionNotAllowed = 529;

    private const int ExplicitXmlNodeConversion = 525;

    private const int InvalidStyleDataType = 8116;

    private const int CollationDependsOnCast = 446;

    private const int NonUnicodeCollationRefused = 459;

    private const int UnsupportedCodePage = 2775;

    private const int EncryptedCodePages = 468;

    private const int DefaultDateStyle = 0x79;

    private const byte NoTypeCode = 0xf2;

    private const byte EncryptedFlag = 0x10;

    private const byte MarkedFlag = 0x40;

    private const byte ForceTrimSourceFlag = 0x04;

    private const byte ExpressionLabel = 3;

    private const uint SensitivityMask = 0x7f;

    private const int TypeNameCapacity = 0x403;

    private const int StyleTypeNameCapacity = 0x301;

    private const int StyleArgumentNumber = 3;

    public bool DeriveExplicitConversion(BoundExpression node, bool raise)
    {
        ArgumentNullException.ThrowIfNull(node);
        var convert = (ConvertOperator)node.Operator;
        var child = node.Children[0]!.Operator;
        var source = child.Type;
        var target = convert.Type;
        if (source.Xvt == 0)
        {
            CompleteConversion(convert, target, TypeInfoConstruction.IsCharacterOrEncryptedCharacter(target) ? (byte)1 : (byte)0, source);
            return true;
        }

        target = MarkTarget(source, target);
        if (!CastAllowed(node, source, target, raise) || !DeriveStyle(node, raise))
        {
            return false;
        }

        DefaultDateStyleOf(convert, source, target);
        if ((source.Xvt == TdsTypeCode.UserDefined || target.Xvt == TdsTypeCode.UserDefined) && _session.UdtNeedsTwoSteps(source, target))
        {
            throw new NotSupportedException("intermediate conversion of a user-defined type");
        }

        return TypeInfoConstruction.IsCharacterOrEncryptedCharacter(target)
            ? CompleteCharacterConversion(node, convert, source, target, raise)
            : CompleteOtherConversion(node, convert, source, target, raise);
    }

    private static void DefaultDateStyleOf(ConvertOperator convert, TypeInfo source, TypeInfo target)
    {
        var characterTarget = target.Ordinal is ConversionTables.Char or ConversionTables.NChar or ConversionTables.VarChar or ConversionTables.NVarChar;
        var timeSource = source.Xvt == TdsTypeCode.Date
            || source.Ordinal is ConversionTables.Time or ConversionTables.DateTime2 or ConversionTables.DateTimeOffset;
        if (convert.Style == 0 && characterTarget && timeSource)
        {
            convert.SetStyle(DefaultDateStyle);
        }
    }

    private TypeInfo MarkTarget(TypeInfo source, TypeInfo target)
    {
        if (target.Xvt == TdsTypeCode.Timestamp)
        {
            target = target with { Flags = (byte)(target.Flags & ~NotNullFlag) };
        }

        if ((source.Flags & EncryptedFlag) != 0 && source.Xvt != TdsTypeCode.UserDefined && EncryptionSupport.IsSupported(target))
        {
            throw new NotSupportedException("conversion of an encrypted operand");
        }

        if ((source.Flags & MarkedFlag) != 0 && source.Xvt != TdsTypeCode.UserDefined && EncryptionSupport.IsSupported(target))
        {
            var held = (byte)((((source.EncryptionByte1A & SensitivityMask) >> 4) % 16) << 4);
            target = target with { Flags = (byte)(target.Flags | MarkedFlag), EncryptionByte1A = held };
        }

        if (TypeInfoConstruction.IsCharacterOrEncryptedCharacter(target))
        {
            target = target with { CollationWord = _session.DefaultCollationWord };
        }

        return target;
    }

    private bool CastAllowed(BoundExpression node, TypeInfo source, TypeInfo target, bool raise)
    {
        if (source.Xvt == UntypedCode)
        {
            var child = node.Children[0]!.Operator;
            child.SetType(target with { Flags = (byte)(target.Flags & ~NotNullFlag) });
            child.Coercibility = TypeInfoConstruction.IsCharacterOrEncryptedCharacter(target) ? (byte)1 : (byte)0;
            return true;
        }

        var verdict = CastCheck.Check(source, target, true, _session).Verdict;
        if (verdict != CastCheck.NotAllowed)
        {
            return true;
        }

        if (!raise)
        {
            return false;
        }

        var line = node.Operator.LineNumber;
        if (source.Xvt == NoTypeCode)
        {
            Errors.Report(new EngineError(ExplicitXmlNodeConversion, 16, 2, ConversionTypeName(target)) { Line = line });
        }
        else
        {
            var sourceName = ConversionTypeName(source);
            var targetName = ConversionTypeName(target);
            Errors.Report(new EngineError(ExplicitConversionNotAllowed, 16, 1, sourceName, targetName) { Line = line });
        }

        return false;
    }

    private static string ConversionTypeName(TypeInfo type)
    {
        var userDefined = type.Xvt == TdsTypeCode.UserDefined;
        return ScalarTypeNames.Instance.Format(type, TypeNameCapacity, userDefined, userDefined, false, true, false);
    }

    private bool DeriveStyle(BoundExpression node, bool raise)
    {
        if (node.Children.Length != 2)
        {
            return true;
        }

        var style = node.Children[1]!.Operator.Type;
        var integral = style.Ordinal is ConversionTables.Smallint or ConversionTables.Int or ConversionTables.Tinyint or ConversionTables.Bigint;
        if (!integral && style.Xvt is not (UntypedCode or 0))
        {
            if (!raise)
            {
                return false;
            }

            var name = ScalarTypeNames.Instance.Format(style, StyleTypeNameCapacity, false, false, false, true, false);
            Errors.Report(new EngineError(InvalidStyleDataType, 16, 1, name, StyleArgumentNumber, "convert") { Line = node.Operator.LineNumber });
        }

        var integer = TypeInfoConstruction.Create(TdsTypeCode.SqlInt, true);
        return CastChild(node, 1, new CastTarget(integer, 0, 0, 0), raise);
    }

    private bool CompleteCharacterConversion(BoundExpression node, ConvertOperator convert, TypeInfo source, TypeInfo target, bool raise)
    {
        var child = node.Children[0]!.Operator;
        target = source.Xvt == TdsTypeCode.UserDefined ? TrimFlagRules.SetNoTrimOn(target) : SetTrimmingAttribute(target, source);
        byte coercibility = 1;
        if (TypeInfoConstruction.IsCharacterOrEncryptedCharacter(source))
        {
            coercibility = child.Coercibility;
            target = target with { CollationWord = source.CollationWord };
            if (coercibility == ExpressionLabel && DependsOnCastCollation(source, target))
            {
                if (raise)
                {
                    Errors.Report(new EngineError(CollationDependsOnCast, 16, 20) { Line = node.Operator.LineNumber });
                }

                return false;
            }
        }

        if (!CheckCollationCast(source, target, raise))
        {
            return false;
        }

        CompleteConversion(convert, target, coercibility, source);
        return true;
    }

    private bool CompleteOtherConversion(BoundExpression node, ConvertOperator convert, TypeInfo source, TypeInfo target, bool raise)
    {
        if (target.Xvt == TdsTypeCode.UserDefined)
        {
            if (source.Xvt is UntypedCode or 0)
            {
                var national = TypeInfoConstruction.CreateWithCollation(TdsTypeCode.NVarChar, true, _session.DefaultCollationWord);
                if (!CastChild(node, 0, new CastTarget(national, 0, 1, 0), raise))
                {
                    return false;
                }
            }

            CompleteConversion(convert, target, 0, source);
            return true;
        }

        if (target.Ordinal is ConversionTables.Binary or ConversionTables.VarBinary)
        {
            target = SetTrimmingAttribute(target, source);
        }

        CompleteConversion(convert, target, 0, source);
        return true;
    }

    private void CompleteConversion(ConvertOperator convert, TypeInfo target, byte coercibility, TypeInfo source)
    {
        var nullable = (source.Flags & NotNullFlag) == 0 || !_session.ConvertsWithoutError(source, target);
        convert.SetType(target with { Flags = nullable ? (byte)(target.Flags & ~NotNullFlag) : (byte)(target.Flags | NotNullFlag) });
        convert.Coercibility = coercibility;
        convert.TypeDerived = true;
    }

    private TypeInfo SetTrimmingAttribute(TypeInfo target, TypeInfo source)
    {
        var padded = Settings.AnsiPaddingOn;
        var sourceNotNull = (source.Flags & NotNullFlag) != 0;
        var on = padded;
        if (!padded)
        {
            on = target.Xvt switch
            {
                TdsTypeCode.VarChar => !TrimFlagRules.ForcesTrim(source) && !(source.Xvt == TdsTypeCode.SqlChar && sourceNotNull),
                TdsTypeCode.Binary or TdsTypeCode.SqlChar => true,
                TdsTypeCode.VarBinary => !TrimFlagRules.ForcesTrim(source) && !(source.Xvt == TdsTypeCode.Binary && sourceNotNull),
                _ => false,
            };
        }

        if (on)
        {
            target = TrimFlagRules.SetNoTrimOn(target);
        }

        return !padded && target.Xvt == TdsTypeCode.SqlChar ? TypeClassPredicates.SetForceTrimOn(target) : target;
    }

    private static bool DependsOnCastCollation(TypeInfo source, TypeInfo target) =>
        TypeClassPredicates.IsNonUnicodeStringOrEncryptedNonUnicodeString(target)
        && (TypeInfoConstruction.IsCharacterOrEncryptedCharacter(source)
            || source.Ordinal is ConversionTables.DateTime or ConversionTables.SmallDateTime or ConversionTables.Date
                or ConversionTables.Time or ConversionTables.DateTime2 or ConversionTables.DateTimeOffset);

    private bool CheckCollationCast(TypeInfo source, TypeInfo target, bool raise)
    {
        if (target.Ordinal is ConversionTables.Text or ConversionTables.Image or ConversionTables.NText
            && !_session.IsLegacyLobTargetEligible(target))
        {
            return false;
        }

        if (EncryptionTypeChange.IsNonUnicode(target.Xvt))
        {
            var collation = target.Xvt is TdsTypeCode.UserDefined or TdsTypeCode.Xml ? 0 : target.CollationWord;
            if (!_session.CanCollateNonNChar(collation))
            {
                return RefuseCollation(NonUnicodeCollationRefused, raise);
            }

            var page = _session.CodePageOfCollation(target.CollationWord);
            if (!_session.IsCodePageSupported(page))
            {
                return RefuseCollation(UnsupportedCodePage, raise, page);
            }
        }

        if (EncryptionTypeChange.IsEncrypted(target)
            && EncryptionTypeChange.IsNonUnicode(target.UnencryptedXvt)
            && EncryptionTypeChange.IsEncrypted(source)
            && EncryptionTypeChange.IsNonUnicode(source.UnencryptedXvt)
            && !EncryptedCast.IsEqualCodePage(source, target, _session.CodePageOfCollation))
        {
            return RefuseCollation(EncryptedCodePages, raise);
        }

        return true;
    }

    private bool RefuseCollation(int number, bool raise, params object?[] arguments)
    {
        if (raise)
        {
            Errors.Report(new EngineError(number, 16, 1, arguments));
        }

        return false;
    }
}
