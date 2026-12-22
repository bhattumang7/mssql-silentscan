namespace SilentScan.Core.Optimizer.Ir;

public sealed partial class ScalarDerivation
{
    private const int CollateOnNonCharacter = 447;

    private const int InvalidCollationName = 448;

    private const int CollateConflict = 446;

    private const int CollationRefusedForLargeObject = 4189;

    private const int CollationRefusedForNonUnicode = 459;

    private const int CodePageRefused = 2775;

    private const int CollateCodePageMismatch = 468;

    private const byte ExplicitLabel = 4;

    private const byte NoCollationLabel = 3;

    public bool DeriveCollate(BoundExpression node, BoundCollate collate, bool raise)
    {
        ArgumentNullException.ThrowIfNull(node);
        ArgumentNullException.ThrowIfNull(collate);
        var child = node.Children[0]!.Operator;
        if (child.Type.Xvt == 0)
        {
            collate.SetType(TypeInfoConstruction.Init(0));
            return true;
        }

        var source = child.Type;
        var target = source;
        if (!TypeInfoConstruction.IsCharacterOrEncryptedCharacter(source))
        {
            return Refuse(raise, new EngineError(CollateOnNonCharacter, 16, 0));
        }

        if (string.Equals(collate.CollationName, "DATABASE_DEFAULT", StringComparison.OrdinalIgnoreCase))
        {
            target = target with { CollationWord = _session.Collations.DatabaseDefaultCollation };
        }
        else if (string.Equals(collate.CollationName, "CATALOG_DEFAULT", StringComparison.OrdinalIgnoreCase))
        {
            target = target with { CollationWord = _session.Collations.CatalogDefaultCollation };
        }
        else
        {
            target = target with
            {
                CollationWord = CollationWords.TryGet(collate.CollationName, out var word)
                    ? word
                    : throw new NotSupportedException($"{nameof(CollationWords)} has no word for {collate.CollationName}; error {InvalidCollationName} is not decided."),
            };
        }

        if (child.Coercibility != ExplicitLabel || CollationOf(source) != CollationOf(target))
        {
            if (child.Coercibility == NoCollationLabel && CastRequirements.ConversionDependsOnSourceCollation(source, target))
            {
                return Refuse(raise, new EngineError(CollateConflict, 16, 6, "COLLATE"));
            }

            if (IsLargeObjectRefusingCollation(target))
            {
                return Refuse(raise, new EngineError(CollationRefusedForLargeObject, 16, 0));
            }

            if (target.Ordinal is >= 22 and <= 24 && !_session.IsLegacyLobTargetEligible(target))
            {
                return false;
            }

            if (CollationCastProblem(source, target) is { } problem)
            {
                return Refuse(raise, problem);
            }
        }

        collate.SetType(TypeInfoEquality.IsEqualCollation(source, target) ? source : target);
        collate.Coercibility = ExplicitLabel;
        collate.TypeDerived = true;
        return true;
    }

    private static bool IsLargeObjectRefusingCollation(TypeInfo target) =>
        target.Ordinal is >= 22 and <= 24
        && (IntrinsicTypeShapes.IsSurrogateAware(target.CollationWord) || IntrinsicTypeShapes.IsUtf8(target.CollationWord));

    private bool Refuse(bool raise, EngineError error)
    {
        if (raise)
        {
            _session.Report(error);
        }

        return false;
    }

    private static int CollationOf(TypeInfo type) => type.Xvt is TdsTypeCode.UserDefined or TdsTypeCode.Xml ? 0 : type.CollationWord;

    private EngineError? CollationCastProblem(TypeInfo source, TypeInfo target)
    {
        EngineError? problem = null;
        if (IsNarrowCharacterOrdinal(target.Ordinal))
        {
            if (!_session.CanCollateNonNChar(CollationOf(target)))
            {
                problem = new EngineError(CollationRefusedForNonUnicode, 16, 1);
            }
            else if (!_session.IsCodePageSupported(_session.Collations.CodePageOfCollation(target.CollationWord)))
            {
                problem = new EngineError(CodePageRefused, 16, 1);
            }
        }

        if (problem is null && (target.Flags & EncryptedFlag) != 0 && target.Xvt != TdsTypeCode.UserDefined
            && IsNarrowCharacterOrdinal(new TypeInfo(target.UnencryptedXvt, 0, 0, 0, 0, 0).Ordinal)
            && (source.Flags & EncryptedFlag) != 0 && source.Xvt != TdsTypeCode.UserDefined
            && IsNarrowCharacterOrdinal(new TypeInfo(source.UnencryptedXvt, 0, 0, 0, 0, 0).Ordinal)
            && !EncryptedCast.IsEqualCodePage(source, target, _session.Collations.CodePageOfCollation))
        {
            problem = new EngineError(CollateCodePageMismatch, 16, 1);
        }

        return problem;
    }

    private static bool IsNarrowCharacterOrdinal(int? ordinal) => ordinal is 13 or 16 or 22;
}
