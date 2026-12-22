using SilentScan.Core.Optimizer.Ir.Operators;

namespace SilentScan.Core.Optimizer.Ir;

public sealed record BoundOutputColumn(string Name, TypeInfo Type);

public sealed partial class SelectBinder : IGroupingEnvironment
{
    private const int FatalSeverity = 25;

    private const int SelectClause = 2;

    private const int InvalidColumn = 207;

    private const int AmbiguousColumn = 209;

    private const byte ImplicitLabel = 2;

    private const byte NotNullFlag = 1;

    private const int ErrorSeverity = 16;

    private const int DistinctTypeError = 421;

    private const int DistinctCollationError = 446;

    private readonly BindSession session;

    private readonly BindColumnSession lookup;

    private readonly ScalarDerivation derivation;

    private int clause = SelectClause;

    private BoundExpression? activeGrouping;

    private readonly TableBinding? enclosing;

    public SelectBinder(BindSession session, TableBinding? enclosing = null)
    {
        this.enclosing = enclosing;
        ArgumentNullException.ThrowIfNull(session);
        this.session = session;
        lookup = BindColumnSession.For(session);
        derivation = new ScalarDerivation(session);
    }

    private readonly QueryBindState query = new() { ClassNo = BoundClassCode.SelectQuery };

    public object Arena => derivation.Arena;

    public IReadOnlyList<BoundOutputColumn> Bind(BoundExpression tree)
    {
        var frame = new SelectFrame(null);
        BindOperator(tree, frame);
        if (HasErrors)
        {
            throw new EngineErrorException(session.Errors.Raised[0].Number);
        }

        return ((SelectQueryOperator)tree.Operator).Output;
    }

    public void Report(EngineError raised) => session.Report(raised);

    internal void BindOperator(BoundExpression node, SelectFrame frame) =>
        ((RelationalOperator)node.Operator).Bind(node, this, frame);

    internal QueryBindState QueryState => query;

    internal bool HasErrors => session.Errors.Raised.Count > 0;

    private void StopOnFatal()
    {
        if (session.Errors.Raised.Any(raised => raised.Severity >= FatalSeverity))
        {
            throw new EngineErrorException(session.Errors.Raised[0].Number);
        }
    }
}
