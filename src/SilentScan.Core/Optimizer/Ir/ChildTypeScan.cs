
namespace SilentScan.Core.Optimizer.Ir;

public static class ChildTypeScan
{
    private const byte UnknownTypeCode = 0;

    public static bool HasChildWithUnknownType(EngineExpr parent, int firstChild) =>
        HasUnknownTypeCode(parent.ChildCount, index => parent.Children[index].ResultTypeCode, firstChild);

    public static bool HasUnknownTypeCode(int childCount, Func<int, byte> typeCodeAt, int firstChild)
    {
        for (var index = (uint)firstChild; index < (uint)childCount; index++)
        {
            if (typeCodeAt((int)index) == UnknownTypeCode)
            {
                return true;
            }
        }

        return false;
    }

    public static bool HasUserDefinedChild(EngineExpr parent)
    {
        for (var index = 0; index < parent.ChildCount; index++)
        {
            if (parent.Children[index].ResultTypeCode == TdsTypeCode.UserDefined)
            {
                return true;
            }
        }

        return false;
    }
}
