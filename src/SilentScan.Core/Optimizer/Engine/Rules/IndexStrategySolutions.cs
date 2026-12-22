namespace SilentScan.Core.Optimizer.Engine.Rules;

public sealed record IndexStrategySolution<TPlan>(TPlan? Plan, int Ordinal = -1)
    where TPlan : class;

public interface IIndexStrategySolutionSource<TPlan>
    where TPlan : class
{
    bool HasForcedSet { get; }

    int IndexCount { get; }

    int MinimumJoinSize { get; }

    TPlan? PrebuiltPlan { get; }

    bool HasFilteredStrategy { get; }

    bool RequiresSort { get; }

    bool FirstIndexProvidesOrder { get; }

    bool HasOutputRemap { get; }

    IndexStrategySolution<TPlan> AssembleForcedSet();

    IndexStrategySolution<TPlan> AssembleIndexJoin(int indexCount);

    TPlan? NextFilteredSolution();

    TPlan AddSort(TPlan plan);

    TPlan AddRemap(TPlan plan);
}

public sealed class IndexStrategySolutions<TPlan>(IIndexStrategySolutionSource<TPlan> source, int initialState = 0)
    where TPlan : class
{
    private const int ForcedState = 0;
    private const int JoinState = 1;
    private const int PrebuiltState = 2;
    private const int FilteredState = 3;
    private const int DoneState = 4;

    private int _cursor;

    public int State { get; private set; } = initialState;

    public bool BuildNext(bool callerHandlesRemap, out TPlan? plan, out int ordinal)
    {
        plan = null;
        ordinal = -1;
        if (State == DoneState)
        {
            return false;
        }

        while (plan is null && State != DoneState)
        {
            switch (State)
            {
                case ForcedState:
                    if (source.HasForcedSet)
                    {
                        (plan, ordinal) = source.AssembleForcedSet();
                    }

                    State++;
                    _cursor = 1;
                    break;

                case JoinState:
                    var count = source.IndexCount;
                    if (_cursor > count)
                    {
                        State = PrebuiltState;
                        _cursor = 1;
                        break;
                    }

                    if (source.MinimumJoinSize < _cursor && _cursor < count)
                    {
                        _cursor = count;
                    }

                    (plan, ordinal) = source.AssembleIndexJoin(_cursor);
                    _cursor++;
                    break;

                case PrebuiltState:
                    if (source.PrebuiltPlan is { } prebuilt)
                    {
                        plan = prebuilt;
                        ordinal = -1;
                    }

                    State++;
                    _cursor = 1;
                    break;

                case FilteredState:
                    if (source.HasFilteredStrategy)
                    {
                        plan = source.NextFilteredSolution();
                    }

                    if (plan is null)
                    {
                        State++;
                    }

                    break;

                default:
                    throw new InvalidOperationException($"Unknown index strategy state {State}.");
            }
        }

        if (plan is not null && source.RequiresSort && !source.FirstIndexProvidesOrder)
        {
            plan = source.AddSort(plan);
        }

        if (plan is not null && source.HasOutputRemap && !callerHandlesRemap)
        {
            plan = source.AddRemap(plan);
        }

        return plan is not null;
    }
}
