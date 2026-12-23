using Microsoft.SqlServer.TransactSql.ScriptDom;

namespace SilentScan.Core.Optimizer.Ir;

public sealed class AlterIndexCompilation(DdlStatementBinder binder)
{
    public void Compile(AlterIndexStatement statement)
    {
        ArgumentNullException.ThrowIfNull(statement);
        var options = new IndexOptionCheck(binder);
        options.CheckWrittenDurations(statement);
        options.CheckAlterIndex(statement.IndexOptions, statement.AlterIndexType, statement.Partition is { All: false });
        throw DdlStatementBinder.NotPorted("IndexAlterExecution");
    }
}
