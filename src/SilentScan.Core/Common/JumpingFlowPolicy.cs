using Microsoft.SqlServer.TransactSql.ScriptDom;

namespace SilentScan.Core.Common;

internal abstract class JumpingFlowPolicy<TState> : IStatementFlowPolicy<TState>
    where TState : struct, IEquatable<TState>
{
    private const int LoopStatesToConverge = 3;

    private Dictionary<string, TState> _labels = new(StringComparer.OrdinalIgnoreCase);

    private readonly Stack<(TState Breaks, TState Continues)> _loops = new();

    private TState _exits;

    private int _labelRevision;

    protected abstract TState Unreachable { get; }

    protected abstract TState ModuleEntry { get; }

    public int WhileFixpointCap => LoopStatesToConverge;

    public bool CatchMayEnterFromAnyTryStatement => true;

    public bool ModelsLoopJumps => true;

    public bool ContinuesPastJumps => true;

    public IDictionary<(WhileStatement Loop, TState Entering), (TState Exit, TState[] Raised)> LoopOutcomes { get; } =
        new Dictionary<(WhileStatement Loop, TState Entering), (TState Exit, TState[] Raised)>();

    protected abstract TState Union(TState a, TState b);

    protected abstract bool IsReachable(TState state);

    protected abstract void Observe(TSqlStatement statement, TState state);

    protected abstract TState Apply(TSqlStatement statement, TState state);

    public TState RunScope(IList<TSqlStatement> statements, TState entering)
    {
        var outerLabels = _labels;
        var outerExits = _exits;
        var outerRevision = _labelRevision;
        _labels = new Dictionary<string, TState>(StringComparer.OrdinalIgnoreCase);
        _exits = Unreachable;

        TState ending;
        int revisionBefore;
        do
        {
            revisionBefore = _labelRevision;
            LoopOutcomes.Clear();
            ending = ProcedureBodyFlowWalker.Walk(statements, entering, this);
        }
        while (_labelRevision != revisionBefore);

        var leaving = Union(ending, _exits);
        _labels = outerLabels;
        _exits = outerExits;
        _labelRevision = outerRevision;
        return leaving;
    }

    public bool IsDeclined(TState state) => false;

    public bool IsDone(TState state) => false;

    public bool StatesEqual(TState a, TState b) => a.Equals(b);

    public TState CloneForBranch(TState state) => state;

    public TState Merge(TState a, TState b) => Union(a, b);

    public TState PerStatement(TSqlStatement statement, TState state)
    {
        if (statement is LabelStatement label && _labels.TryGetValue(label.Value.TrimEnd(':'), out var arriving))
        {
            state = Union(state, arriving);
        }

        Observe(statement, state);

        var nested = statement switch
        {
            ProcedureStatementBodyBase procedure => procedure.StatementList,
            TriggerStatementBody trigger => trigger.StatementList,
            _ => null,
        };
        if (nested is not null)
        {
            RunScope(nested.Statements, ModuleEntry);
        }

        if (!IsReachable(state))
        {
            return state;
        }

        Remember(statement, state);
        return Apply(statement, state);
    }

    public TState OnReturn(TState state, TSqlStatement statement) => Unreachable;

    public TState OnThrow(TState state) => Unreachable;

    public TState OnGoTo(TState state) => Unreachable;

    public TState OnLoopJump(TState state) => Unreachable;

    public void OnEnterLoop() => _loops.Push((Unreachable, Unreachable));

    public TState OnLoopIterationEnd(TState state) => Union(state, _loops.Peek().Continues);

    public TState OnExitLoop(TState state) => Union(state, _loops.Pop().Breaks);

    public virtual void OnLoopBackEdge(WhileStatement loop, TState state)
    {
    }

    private void Remember(TSqlStatement statement, TState state)
    {
        switch (statement)
        {
            case GoToStatement jump:
                Arrive(jump.LabelName.Value.TrimEnd(':'), state);
                break;

            case BreakStatement when _loops.Count > 0:
                var (breaks, continues) = _loops.Pop();
                _loops.Push((Union(breaks, state), continues));
                break;

            case ContinueStatement when _loops.Count > 0:
                var loop = _loops.Pop();
                _loops.Push((loop.Breaks, Union(loop.Continues, state)));
                break;

            case ReturnStatement or ThrowStatement:
                _exits = Union(_exits, state);
                break;
        }
    }

    private void Arrive(string label, TState state)
    {
        var known = _labels.GetValueOrDefault(label, Unreachable);
        var joined = Union(known, state);
        if (!joined.Equals(known))
        {
            _labels[label] = joined;
            _labelRevision++;
        }
    }
}
