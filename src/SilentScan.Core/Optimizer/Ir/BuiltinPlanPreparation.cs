namespace SilentScan.Core.Optimizer.Ir;

public sealed class BuiltinOptimizerContext
{
    public required int CompatibilityLevel { get; init; }

    public int LikeRangeVersion { get; init; }

    public uint LikeRangeFlags { get; init; }

    public bool JsonBuiltinSeen { get; set; }

    public bool NotParallel { get; set; }

    public int NotParallelReason { get; set; }
}

public sealed class BuiltinPlanQuery
{
    public bool KeepsParameterOrder { get; init; }

    public BuiltinOptimizerContext? OptimizerContext { get; init; }
}

public readonly record struct SessionContextSwitches(bool FeatureSwitch, bool GlobalTraceFlag, bool SessionTraceFlag11042)
{
    public bool Any => FeatureSwitch || GlobalTraceFlag || SessionTraceFlag11042;
}

public static class BuiltinPlanPreparation
{
    public const int NonParallelizableIntrinsicFunctionReason = 11;

    private const int RangePartitionId = 0x18;

    private const int ChecksumId = 0x12;

    private const int HashWithModId = 0x13;

    private const int FormatMessageId = 0x49;

    private const int BinaryChecksumId = 0x4d;

    private const int CrcId = 0x4e;

    private const int LedgerHashId = 0x266;

    private const int LedgerHashIntoTransactionId = 0x267;

    private const int LikeId = 0x1ad;

    private const int RegexpLikeId = 0x28f;

    private const int PartialUpdateId = 0xb1;

    private const int JsonInplaceModifyId = 0x235;

    private const int JsonValueId = 0x232;

    private const int JsonContainsId = 0x236;

    private const int JsonPathExistsId = 0x271;

    private const int SessionContextId = 0x82;

    private const int SerialSessionContextBelow = 150;

    private const int LikeArgumentsKept = 3;

    private const int LikeRangeMinimumVersion = 200;

    private const uint LikeRangeEnabledBits = 0xc0;

    private const int LikeRangeArguments = 6;

    private const string SerialCheckArena = "serial plan";

    public static void Prepare(
        BoundExpression expr,
        BuiltinRuleEntry entry,
        BuiltinPlanQuery query,
        SessionContextSwitches switches,
        Action<BoundExpression> cacheIdentity)
    {
        ArgumentNullException.ThrowIfNull(expr);
        ArgumentNullException.ThrowIfNull(query);
        ArgumentNullException.ThrowIfNull(cacheIdentity);
        var id = entry.Id;
        if (!query.KeepsParameterOrder && ReversesArguments(id, expr.Children.Length))
        {
            Array.Reverse(expr.Children);
        }

        var context = query.OptimizerContext;
        if (id is 0x1d or 0x4b or 0x4c or 0x56 or 0x5a or 0x5b)
        {
            cacheIdentity(expr);
        }
        else if (id is JsonValueId or JsonContainsId or JsonPathExistsId)
        {
            if (context is not null)
            {
                context.JsonBuiltinSeen = true;
            }
        }
        else if (id == LikeId && expr.Children.Length > LikeArgumentsKept && query.KeepsParameterOrder && context is not null
            && !(context.LikeRangeVersion >= LikeRangeMinimumVersion && (context.LikeRangeFlags & LikeRangeEnabledBits) == LikeRangeEnabledBits && LikeHasRange(expr)))
        {
            expr.LimitChildren(LikeArgumentsKept);
        }

        var parallelAllowed = context is null || context.CompatibilityLevel >= SerialSessionContextBelow;
        var serialSessionContext = id == SessionContextId && (switches.Any || !parallelAllowed);
        if ((serialSessionContext || BuiltinProperties.ForcesSerialPlan(id)) && context is not null)
        {
            context.NotParallel = true;
            context.NotParallelReason = NonParallelizableIntrinsicFunctionReason;
        }
    }

    public static bool ForcesSerialPlan(string functionName, int argumentCount, int compatibilityLevel, SessionContextSwitches switches)
    {
        if (BuiltinRuleTable.FindAny(functionName, argumentCount) is not { } entry)
        {
            return false;
        }

        var context = new BuiltinOptimizerContext { CompatibilityLevel = compatibilityLevel };
        var node = new BoundExpression(new BoundIntrinsic(SerialCheckArena, entry), new BoundExpression?[argumentCount]);
        Prepare(node, entry, new BuiltinPlanQuery { KeepsParameterOrder = true, OptimizerContext = context }, switches, _ => { });
        return context.NotParallel;
    }

    public static bool LikeHasRange(BoundExpression expr)
    {
        ArgumentNullException.ThrowIfNull(expr);
        var children = expr.Children;
        if (children.Length != LikeRangeArguments || children[0]!.Operator.ClassNo != ScalarClassNo.Identifier)
        {
            return false;
        }

        for (var index = 1; index < LikeRangeArguments; index++)
        {
            if (children[index]!.Operator.ClassNo != ScalarClassNo.Constant)
            {
                return false;
            }
        }

        return children[3]!.Operator is BoundConstant { Value.IsNull: false } && children[4]!.Operator is BoundConstant { Value.IsNull: false };
    }

    private static bool ReversesArguments(int id, int count) =>
        count >= LikeArgumentsKept
            ? id is not (LikeId or RegexpLikeId or PartialUpdateId or JsonInplaceModifyId)
            : id is FormatMessageId or BinaryChecksumId or ChecksumId or HashWithModId or LedgerHashId or LedgerHashIntoTransactionId or CrcId or RangePartitionId;
}
