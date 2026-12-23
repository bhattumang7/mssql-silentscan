using Microsoft.SqlServer.TransactSql.ScriptDom;
using SilentScan.Core.Catalog;
using SilentScan.Core.Optimizer.Algebrizer;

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

    public bool? AnsiNullDefaultOn { get; init; }

    public IReadOnlyList<string> IncorrectSetOptions { get; init; } = [];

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

    internal EngineErrorException Raise(int number, int state, params object?[] arguments) =>
        RaiseWithSeverity(ErrorSeverity, number, state, arguments);

    internal EngineErrorException RaiseWithSeverity(int severity, int number, int state, params object?[] arguments)
    {
        session.Report(new EngineError(number, severity, state, arguments));
        return new EngineErrorException(number);
    }

    internal EngineErrorException RaiseFromParser(int number, int state, params object?[] arguments)
    {
        session.Report(new EngineError(number, null, state, arguments));
        return new EngineErrorException(number);
    }

    internal void Report(EngineError message) => session.Report(message);

    internal string DatabaseCollationName => session.Collations.DatabaseCollationName;

    internal bool CanCollateNonNChar(int collationWord) => session.CanCollateNonNChar(collationWord);

    internal (TypeInfo Type, uint PropertyFlags) BindSelected(SelectStatement select, DatabaseCatalog catalog)
    {
        var inner = new BindSession
        {
            Settings = session.Settings,
            Catalog = BindCatalog.From(catalog),
            Collations = session.Collations,
        };
        try
        {
            var selection = new SelectBinder(inner);
            var tree = new QueryTreeBuilder(inner, selection.Arena).Build(select);
            var type = selection.Bind(tree)[0].Type;
            return (type, selection.PropertyFlags);
        }
        catch (EngineErrorException)
        {
            foreach (var raised in inner.Errors.Raised)
            {
                session.Report(raised);
            }

            throw;
        }
    }

    internal static NotSupportedException NotPorted(string step) => new($"{step} is not ported.");
}
