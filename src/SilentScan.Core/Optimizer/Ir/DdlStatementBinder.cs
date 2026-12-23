using Microsoft.SqlServer.TransactSql.ScriptDom;
using SilentScan.Core.Catalog;
using SilentScan.Core.Optimizer.Algebrizer;
using SilentScan.Core.Parsing;
using SilentScan.Core.TypeInference;

namespace SilentScan.Core.Optimizer.Ir;

public sealed class DdlStatementBinder
{
    private const int ErrorSeverity = 16;

    private const string SourceSchema = "dbo";

    private const string SourceTable = "scalar_source";

    private readonly BindSession session;

    private readonly StringComparer names;

    private readonly Dictionary<string, TableDefineState> tables;

    public DdlStatementBinder(BindSession session, StringComparer names)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(names);
        this.session = session;
        this.names = names;
        tables = new Dictionary<string, TableDefineState>(names);
    }

    public bool? AnsiNullDefaultOn { get; init; }

    public IReadOnlyList<string> IncorrectSetOptions { get; init; } = [];

    public DataSpaceCatalog DataSpaces { get; init; } = new();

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
            case AlterTableAddTableElementStatement add:
                new CreateTableCompilation(this, session.Settings, names).CompileAlterAdd(add, TakeTable(add.SchemaObjectName));
                break;
            case AlterIndexStatement alter:
                new AlterIndexCompilation(this).Compile(alter);
                break;
            default:
                throw new NotSupportedException($"The {statement.GetType().Name} statement is not ported.");
        }
    }

    internal void Record(SchemaObjectName name, TableDefineState table) => tables[TableKey(name)] = table;

    private TableDefineState? TakeTable(SchemaObjectName name) => tables.Remove(TableKey(name), out var table) ? table : null;

    private static string TableKey(SchemaObjectName name) => $"{name.SchemaIdentifier?.Value ?? "dbo"}.{name.BaseIdentifier.Value}";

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

    internal void CheckImplicitConversion(TypeInfo source, TypeInfo target)
    {
        var result = ImplicitConversionCheck.Check(source, target, true, false, session);
        if (result.Allowed)
        {
            return;
        }

        if (result.ErrorNumber <= 0)
        {
            throw NotPorted("ImplicitConversionRefusal");
        }

        session.Report(ConversionErrorReport.Create(result.ErrorNumber, source, target, null, null, 0));
        throw new EngineErrorException(result.ErrorNumber);
    }

    internal string DatabaseCollationName => session.Collations.DatabaseCollationName;

    internal bool CanCollateNonNChar(int collationWord) => session.CanCollateNonNChar(collationWord);

    internal (TypeInfo Type, uint PropertyFlags) BindScalar(
        ScalarExpression expression,
        TableDefineState state,
        string parseStep,
        bool defaultConstraint = false)
    {
        var tokens = expression.ScriptTokenStream;
        var text = string.Concat(Enumerable.Range(expression.FirstTokenIndex, expression.LastTokenIndex - expression.FirstTokenIndex + 1)
            .Select(index => tokens[index].Text));
        var catalog = new DatabaseCatalog { DefaultCollation = new Collation(DatabaseCollationName) };
        var columns = state.Columns
            .Select(column => new CatalogColumn(column.Name, column.SqlType, !column.NotNullable, column.Identity, false, false))
            .ToList();
        catalog.AddOrReplace(new CatalogTable(SourceSchema, SourceTable, CatalogTableKind.Table, columns, [], string.Empty, 0));
        var parsed = SqlScriptParser.ParseText(string.Empty, $"SELECT {text} FROM [{SourceSchema}].[{SourceTable}];");
        return parsed is { Errors.Count: 0, Fragment: TSqlScript { Batches: [{ Statements: [SelectStatement select] }] } }
            ? BindSelected(select, catalog, defaultConstraint)
            : throw NotPorted(parseStep);
    }

    internal (TypeInfo Type, uint PropertyFlags) BindSelected(SelectStatement select, DatabaseCatalog catalog, bool defaultConstraint = false)
    {
        var inner = new BindSession
        {
            Settings = session.Settings,
            Catalog = BindCatalog.From(catalog),
            Collations = session.Collations,
            BindsDefaultConstraint = defaultConstraint,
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
