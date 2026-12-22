
namespace SilentScan.Core.Optimizer.Ir;

public static class ChildTypeScan
{
    private const byte UnknownTypeCode = 0;

    public static bool HasChildWithUnknownType(EngineExpr parent, int firstChild)
    {
        for (var index = (uint)firstChild; index < (uint)parent.ChildCount; index++)
        {
            if (parent.Children[(int)index].ResultTypeCode == UnknownTypeCode)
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
