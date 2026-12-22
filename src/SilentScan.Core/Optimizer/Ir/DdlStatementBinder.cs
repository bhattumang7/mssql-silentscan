using Microsoft.SqlServer.TransactSql.ScriptDom;

namespace SilentScan.Core.Optimizer.Ir;

public sealed class DdlStatementBinder
{
    private const int ErrorSeverity = 16;

    private readonly BindSession session;

    private readonly StringComparer names;

    public DdlStatementBinder(BindSession session, StringComparer names)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(names);
        this.session = session;
        this.names = names;
    }

    public void Bind(TSqlStatement statement)
    {
        ArgumentNullException.ThrowIfNull(statement);
        switch (statement)
        {
            case CreateTableStatement table:
                new CreateTableCompilation(this, session.Settings, names).Compile(table);
                break;
            case CreateIndexStatement index:
                new CreateIndexCompilation(this, session.Settings, names).Compile(index);
                break;
            default:
                throw new NotSupportedException($"The {statement.GetType().Name} statement is not ported.");
        }
    }

    internal EngineErrorException Raise(int number, int state, params object?[] arguments)
    {
        session.Report(new EngineError(number, ErrorSeverity, state, arguments));
        return new EngineErrorException(number);
    }

    internal EngineErrorException RaiseFromParser(int number, int state, params object?[] arguments)
    {
        session.Report(new EngineError(number, null, state, arguments));
        return new EngineErrorException(number);
    }

    internal void Report(EngineError message) => session.Report(message);

    internal static NotSupportedException NotPorted(string step) => new($"{step} is not ported.");
}
