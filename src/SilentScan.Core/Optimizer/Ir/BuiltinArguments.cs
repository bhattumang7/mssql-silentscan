namespace SilentScan.Core.Optimizer.Ir;

public static class BuiltinArguments
{
    private const int LogId = 0xa3;

    private const int RoundId = 0xd0;

    private const byte UntypedCode = 0x1f;

    private const byte OmittedTag = 0xff;

    private const byte NotNullFlag = 1;

    private const byte CoercibleLabel = 1;

    public static BoundExpression[] Complete(object arena, BuiltinRuleEntry entry, IReadOnlyList<BoundExpression> written, bool fillsLogAndRound)
    {
        ArgumentNullException.ThrowIfNull(written);
        var arguments = written.ToList();
        if (arguments.Count >= entry.MaxArguments || BuiltinFlags.TakesVariableArguments(entry.Id))
        {
            return [.. arguments];
        }

        if (fillsLogAndRound && entry.Id == LogId)
        {
            arguments.Add(Constant(arena, TypeInfoConstruction.Create(TdsTypeCode.SqlFloat, false), new RuleConstant(false, false, 0, 0, "2.718281828459045")));
        }
        else if (fillsLogAndRound && entry.Id == RoundId)
        {
            arguments.Add(IntConstant(arena, 0));
        }

        while (arguments.Count < entry.MaxArguments)
        {
            arguments.Add(Omitted(arena));
        }

        return [.. arguments];
    }

    public static BoundExpression IntConstant(object arena, int value) =>
        Constant(arena, TypeInfoConstruction.Create(TdsTypeCode.SqlInt, false), new RuleConstant(false, false, value, 0, value.ToString(System.Globalization.CultureInfo.InvariantCulture)));

    private static BoundExpression Omitted(object arena) =>
        new(new BoundConstant(arena, TypeInfoConstruction.Init(UntypedCode) with { Flags = NotNullFlag }, new RuleConstant(false, false, 0, OmittedTag), 0));

    private static BoundExpression Constant(object arena, TypeInfo type, RuleConstant value) =>
        new(new BoundConstant(arena, type, value, CoercibleLabel));
}
