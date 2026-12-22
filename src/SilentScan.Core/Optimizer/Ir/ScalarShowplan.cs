namespace SilentScan.Core.Optimizer.Ir;

public sealed record IdentifierShowplanElement(IReadOnlyList<object> Elements);

public sealed record IntrinsicShowplanElement(string FunctionName, bool SingleByteText, IReadOnlyList<object> Elements);

public static class ScalarShowplan
{
    private const ulong MinimumStackBytes = 0x20000;

    private const int StackExhaustedError = 8630;

    private const int StackExhaustedSeverity = 17;

    private const int StackExhaustedState = 34;

    private const int CollateId = 0x46;

    private const int LikeId = 0x1ad;

    private const int LikeShownArguments = 2;

    public static IdentifierShowplanElement Identifier(Func<object?> renderReference, IStackBudget stack, IEngineErrorSink errors)
    {
        ArgumentNullException.ThrowIfNull(renderReference);
        ArgumentNullException.ThrowIfNull(stack);
        ArgumentNullException.ThrowIfNull(errors);
        if (stack.AvailableStackBytes < MinimumStackBytes)
        {
            errors.Report(new EngineError(StackExhaustedError, StackExhaustedSeverity, StackExhaustedState));
        }

        var reference = renderReference();
        return new IdentifierShowplanElement(reference is null ? [] : [reference]);
    }

    public static IntrinsicShowplanElement Intrinsic(string name, BuiltinRuleEntry entry, int argumentCount, Func<int, object?> renderChild)
    {
        ArgumentNullException.ThrowIfNull(name);
        ArgumentNullException.ThrowIfNull(renderChild);
        var shown = entry.Id switch
        {
            CollateId => 0,
            LikeId => LikeShownArguments,
            _ => argumentCount,
        };
        var elements = new List<object>();
        if (!BuiltinProperties.HidesShowplanArguments(entry.Id))
        {
            for (var index = 0; index < shown; index++)
            {
                if (renderChild(index) is { } child)
                {
                    elements.Add(child);
                }
            }
        }

        return new IntrinsicShowplanElement(name, name.All(c => (c & 0xff00) == 0), elements);
    }
}
