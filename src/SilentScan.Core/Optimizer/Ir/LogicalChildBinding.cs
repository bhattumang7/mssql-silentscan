namespace SilentScan.Core.Optimizer.Ir;

public sealed class BindEnvironment
{
    public bool ScalarContextFlag { get; set; }
}

public abstract class ScalarTreeBinder
{
    public abstract EngineExpr? BindScalarTree(EngineExpr expr, BindEnvironment environment, uint flags, bool negated);
}

public static class LogicalChildBinding
{
    private const int LargestMaskedKind = 7;

    private const uint MaskedKinds = 0x85;

    private const int KindKeepingOldFlag = 5;

    private const int KindSettingFlagFirst = 0;

    private const int KindSettingFlagSecond = 2;

    public static EngineExpr? BindChildScalarTree(
        int kind,
        EngineExpr expr,
        BindEnvironment environment,
        uint flags,
        bool negated,
        ScalarTreeBinder binder)
    {
        var kindInMask = (uint)kind <= LargestMaskedKind && ((MaskedKinds >> kind) & 1) != 0;
        var argument = kindInMask ? negated : !negated;
        var oldFlag = environment.ScalarContextFlag;
        var newFlag = FlagDuringBind(kind, kindInMask, oldFlag);
        environment.ScalarContextFlag = newFlag;
        var result = binder.BindScalarTree(expr, environment, flags, argument);
        environment.ScalarContextFlag = oldFlag;
        return result;
    }

    private static bool FlagDuringBind(int kind, bool kindInMask, bool oldFlag)
    {
        if (kindInMask)
        {
            if (kind == KindSettingFlagFirst)
            {
                return true;
            }

            if (kind == KindSettingFlagSecond)
            {
                return true;
            }

            return false;
        }

        return kind == KindKeepingOldFlag && oldFlag;
    }
}
