namespace SilentScan.Core.Optimizer.Ir;

public enum ConvertTransformKind
{
    Kept = 0,
    Dropped = 1,
    UdtFunction = 2,
}

public readonly record struct ConvertTransform(ConvertTransformKind Kind, int ConversionCode, string? MethodName, bool MarksQueryUdt, bool ChildTakesCoercibility);

public readonly record struct ConvertNode(TypeInfo Target, TypeInfo Child, uint Mode, bool NamesColumn, bool SubstitutesColumnChild);

public interface IConvertTransformEnvironment
{
    bool IsEqualForConversion(TypeInfo child, TypeInfo target);

    bool CorrectConversionSemantics { get; }

    bool ChildColumnBlocksDrop { get; }
}

public static class ConvertNodeTransform
{
    public const uint CompatibilityMode = 2;

    public const int BinaryToUdtCode = 3;

    public const int StringFromUdtCode = 4;

    public const int ParseUdtCode = 0xb;

    public const int XmlFromUdtCode = 0x20;

    public const int UdtFromXmlCode = 0x21;

    public const string ParseMethod = "Parse";

    public const string StringMethod = "ToString";

    private static readonly byte[] CharacterTargets = [TdsTypeCode.VarChar, TdsTypeCode.SqlChar, TdsTypeCode.NVarChar, TdsTypeCode.NChar];

    public static ConvertTransform Decide(ConvertNode node, IConvertTransformEnvironment environment)
    {
        var target = node.Target;
        var child = node.Child;
        if (child.Xvt == 0)
        {
            return Keep(false);
        }

        var marksUdt = target.Xvt == TdsTypeCode.UserDefined;
        if (environment.IsEqualForConversion(child, target) && child.Dword4 == target.Dword4 && CanDrop(node, environment))
        {
            return new ConvertTransform(ConvertTransformKind.Dropped, 0, null, marksUdt, true);
        }

        if (target.Xvt == TdsTypeCode.UserDefined)
        {
            return FromUdtTarget(child, marksUdt);
        }

        if (child.Xvt == TdsTypeCode.UserDefined)
        {
            if (Array.IndexOf(CharacterTargets, target.Xvt) >= 0)
            {
                return new ConvertTransform(ConvertTransformKind.UdtFunction, StringFromUdtCode, StringMethod, false, false);
            }

            return target.Xvt == TdsTypeCode.Xml
                ? new ConvertTransform(ConvertTransformKind.UdtFunction, XmlFromUdtCode, null, false, false)
                : Keep(false);
        }

        return Keep(false);
    }

    private static bool CanDrop(ConvertNode node, IConvertTransformEnvironment environment)
    {
        if (node.Mode == CompatibilityMode && environment.CorrectConversionSemantics)
        {
            return false;
        }

        return !(node.NamesColumn && node.SubstitutesColumnChild && environment.ChildColumnBlocksDrop);
    }

    private static ConvertTransform FromUdtTarget(TypeInfo child, bool marksUdt)
    {
        if (child.Xvt == TdsTypeCode.UserDefined)
        {
            return Keep(marksUdt);
        }

        if (child.Xvt == TdsTypeCode.Xml)
        {
            return new ConvertTransform(ConvertTransformKind.UdtFunction, UdtFromXmlCode, null, marksUdt, false);
        }

        return child.Xvt is TdsTypeCode.Binary or TdsTypeCode.VarBinary
            ? new ConvertTransform(ConvertTransformKind.UdtFunction, BinaryToUdtCode, null, marksUdt, false)
            : new ConvertTransform(ConvertTransformKind.UdtFunction, ParseUdtCode, ParseMethod, marksUdt, false);
    }

    private static ConvertTransform Keep(bool marksUdt) => new(ConvertTransformKind.Kept, 0, null, marksUdt, false);
}
