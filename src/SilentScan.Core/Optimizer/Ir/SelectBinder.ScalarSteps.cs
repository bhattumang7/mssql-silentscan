using SilentScan.Core.Optimizer.Ir.Operators;

namespace SilentScan.Core.Optimizer.Ir;

public sealed partial class SelectBinder
{
    private const byte RowTypeCode = 0xf2;

    private const int TextPointerIntrinsic = 0x1d4;

    private const int EmbeddingIntrinsic = 0x28b;

    private const int NextTextIntrinsic = 0xf0;

    private const int ImageIntrinsic = 0x152;

    private const int TextIntrinsic = 0x187;

    private const int SequentialGuidIntrinsic = 0xcf;

    private const int LeftIntrinsic = 0x186;

    private const int PowerIntrinsic = 0x191;

    private const int LikeIntrinsic = 0x1ad;

    private const int UnrecognizedFunctionError = 195;

    private const int DefaultOnlyFunctionError = 302;

    private const int SideEffectInFunctionError = 443;

    private const int BinaryChecksumIntrinsic = 0x4d;

    private const int NothingToChecksumError = 8184;

    private const byte NullCode = 0x1f;

    private static readonly HashSet<int> SideEffectingIntrinsics =
    [
        0xf, 0x1d, 0x2c, 0x56, 0x5a, 0x5b, 0x5c, 0x5d, 0x5f, 0x73, 0x79, 0x7c, 0xa0, 0xa9, 0xae, 0xb9, 0xcf, 0xe0, 0x104, 0x117,
        0x134, 0x166, 0x169, 0x175, 0x1a2, 0x1b6, 0x1c8, 0x1cf, 0x267, 0x268, 0x269,
    ];

    private static readonly HashSet<int> UnportedTransforms =
    [
        0x84, 0xb1, 0xb6, 0xd9, 0x13a, 0x14d, 0x1d5, 0x1d8, 0x1e6, 0x28f, 0x294, 0x295, 0x296, 0x297, 0x298, 0x299, 0x29a, 0x29b,
    ];

    public bool WithinFunction { get; init; }

    internal void BindBuiltinSelf(BoundExpression expression, BoundIntrinsic intrinsic)
    {
        if (expression.Children.Any(child => child?.Operator.Type.Xvt == RowTypeCode))
        {
            throw new NotSupportedException("built-in argument of a row type");
        }

        var id = intrinsic.Entry.Id;
        if (WithinFunction && SideEffectingIntrinsics.Contains(id))
        {
            session.Report(new EngineError(SideEffectInFunctionError, ErrorSeverity, 1, intrinsic.Entry.Name) { Line = intrinsic.LineNumber });
        }

        switch (id)
        {
            case NextTextIntrinsic or ImageIntrinsic or TextIntrinsic:
                session.Report(new EngineError(UnrecognizedFunctionError, 15, 2, intrinsic.Entry.Name) { Line = intrinsic.LineNumber });
                break;
            case TextPointerIntrinsic or EmbeddingIntrinsic:
                throw new NotSupportedException($"binding step of function {intrinsic.Entry.Name}");
        }
    }

    internal BoundExpression TransformBuiltin(BoundExpression expression, BoundIntrinsic intrinsic)
    {
        var id = intrinsic.Entry.Id;
        if (UnportedTransforms.Contains(id))
        {
            throw new NotSupportedException($"transform of function {intrinsic.Entry.Name}");
        }

        if (id is PowerIntrinsic or LikeIntrinsic && expression.Children.All(child => child is null || child.Operator.Type.Xvt != 0))
        {
            throw new NotSupportedException($"transform of function {intrinsic.Entry.Name}");
        }

        if (id == LeftIntrinsic)
        {
            return LeftAsSubstring(expression, intrinsic);
        }

        if (id == BinaryChecksumIntrinsic)
        {
            return KeepChecksumArguments(expression, intrinsic);
        }

        if (id == SequentialGuidIntrinsic && !session.BindsDefaultConstraint)
        {
            session.Report(new EngineError(DefaultOnlyFunctionError, ErrorSeverity, 0) { Line = intrinsic.LineNumber });
        }

        return intrinsic.Type.Xvt == TdsTypeCode.Xml ? throw new NotSupportedException("transform of an xml function result") : expression;
    }

    internal static BoundExpression TransformConversion(BoundExpression expression, BoundConvert convert)
    {
        var child = expression.Children[0]!;
        var source = child.Operator.Type;
        var target = convert.Type;
        if (source.Xvt == 0)
        {
            return expression;
        }

        if (source.Xvt is TdsTypeCode.Xml or TdsTypeCode.UserDefined || target.Xvt is TdsTypeCode.Xml or TdsTypeCode.UserDefined)
        {
            throw new NotSupportedException("transform of an xml or CLR type conversion");
        }

        if (child.Operator is IdentifierOperator { Value: TableColumnValueReference }
            && TypeInfoEquality.IsEqual(source with { Dword4 = target.Dword4 }, target, true, false, true))
        {
            throw new NotSupportedException("conversion of a column to its own type: the column guard of the conversion transform");
        }

        if (!TypeInfoEquality.IsEqual(source, target, true, false, true) || source.Dword4 != target.Dword4)
        {
            return expression;
        }

        child.Operator.Coercibility = convert.Coercibility;
        return child;
    }

    private BoundExpression KeepChecksumArguments(BoundExpression expression, BoundIntrinsic intrinsic)
    {
        var kept = expression.Children
            .Select(child => child!)
            .Where(child => child.Operator.Type.Xvt != NullCode
                && ComparableTypes.IsComparable(child.Operator.Type, session.Settings.ComparesVectorsUnderInternalSecurity, word => CollationWords.TryGetName(word, out _)))
            .ToArray();
        if (kept.Length == 0)
        {
            session.Report(new EngineError(NothingToChecksumError, ErrorSeverity, 1) { Line = intrinsic.LineNumber });
        }

        return new BoundExpression(intrinsic, kept);
    }

    private BoundExpression LeftAsSubstring(BoundExpression expression, BoundIntrinsic intrinsic)
    {
        var entry = BuiltinRuleTable.Find("substring", 3) ?? throw new NotSupportedException("function SUBSTRING");
        var value = expression.Children[0]!;
        var start = HeldStringLength.IsUnlimitedStringOrBinary(value.Operator.Type)
            ? new BoundExpression(new BoundConstant(Arena, TypeInfoConstruction.Create(TdsTypeCode.BigInt, false), new RuleConstant(false, false, 1, 0, "1"), 1))
            : BuiltinArguments.IntConstant(Arena, 1);
        var substring = new BoundIntrinsic(Arena, entry);
        substring.CopyHeaderFrom(intrinsic);
        substring.SetType(intrinsic.Type);
        substring.TypeDerived = true;
        return new BoundExpression(substring, value, start, expression.Children[1]);
    }
}
