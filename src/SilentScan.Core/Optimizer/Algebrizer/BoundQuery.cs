using Microsoft.SqlServer.TransactSql.ScriptDom;
using SilentScan.Core.Optimizer.Ir;

namespace SilentScan.Core.Optimizer.Algebrizer;

public sealed record BoundQuery(
    RelOp Root,
    ColRefTable ColRefs,
    IReadOnlyList<OptimizerHint> QueryHints)
{
    public DmlTarget? Target { get; init; }
}
