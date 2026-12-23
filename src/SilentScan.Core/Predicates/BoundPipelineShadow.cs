using Microsoft.SqlServer.TransactSql.ScriptDom;
using SilentScan.Core.Catalog;
using SilentScan.Core.Common;
using SilentScan.Core.Optimizer.Algebrizer;
using SilentScan.Core.Optimizer.Ir;
using SilentScan.Core.Optimizer.Ir.Normalization;
using SilentScan.Core.Parsing;
using SilentScan.Core.TypeInference;

namespace SilentScan.Core.Predicates;

public enum BoundPipelineOutcome
{
    Bound,
    Unsupported,
    Error,
    Defect,
}

public sealed record BoundPipelineRecord(string SourcePath, int Line, BoundPipelineOutcome Outcome, string Detail);

public sealed class BoundPipelineShadow
{
    private static readonly (string Name, SetOptions Option, bool Incorrect)[] IndexedColumnOptions =
    [
        ("ANSI_NULLS", SetOptions.AnsiNulls, false),
        ("QUOTED_IDENTIFIER", SetOptions.QuotedIdentifier, false),
        ("CONCAT_NULL_YIELDS_NULL", SetOptions.ConcatNullYieldsNull, false),
        ("ANSI_WARNINGS", SetOptions.AnsiWarnings, false),
        ("ANSI_PADDING", SetOptions.AnsiPadding, false),
        ("NUMERIC_ROUNDABORT", SetOptions.NumericRoundAbort, true),
    ];

    private readonly List<BoundPipelineRecord> records = [];

    public IReadOnlyList<BoundPipelineRecord> Records => records;

    public void Run(IReadOnlyList<SqlParseResult> parseResults, DatabaseCatalog scanned)
    {
        ArgumentNullException.ThrowIfNull(parseResults);
        ArgumentNullException.ThrowIfNull(scanned);
        var catalog = CatalogBuilder.Build(parseResults);
        catalog.DefaultCollation = scanned.DefaultCollation;
        catalog.IsLedgerOn = scanned.IsLedgerOn;
        catalog.CatalogCollationType = scanned.CatalogCollationType;
        catalog.IsContained = scanned.IsContained;
        catalog.DataSpaces.Merge(scanned.DataSpaces);
        catalog.IsAnsiNullDefaultOn = scanned.IsAnsiNullDefaultOn;
        var statements = new List<(string SourcePath, TSqlStatement Statement, Dictionary<string, DataTypeReference> Variables, bool WithinFunction, bool? DefaultNullable, IReadOnlyList<string> IncorrectSetOptions)>();
        foreach (var parsed in parseResults)
        {
            var collector = new Collector();
            parsed.Fragment.Accept(collector);
            var nullDefaults = AnsiNullDfltFlowResolver.ResolveSettings(parsed.Fragment);
            var incorrect = IndexedColumnOptions
                .Select(option => (option.Name, Statements: SetOptionByStatementResolver.ResolveCertain(parsed.Fragment, option.Option, option.Incorrect)))
                .ToList();
            statements.AddRange(collector.Statements.Select(item => (
                parsed.SourcePath,
                item.Statement,
                item.Variables,
                collector.Encloses(item.Statement),
                DefaultNullable(catalog, nullDefaults, item.Statement),
                (IReadOnlyList<string>)incorrect.Where(option => option.Statements.GetValueOrDefault(item.Statement)).Select(option => option.Name).ToList())));
            foreach (var view in collector.Views)
            {
                Register(catalog, view);
            }
        }

        ScriptViewColumns.Fill(catalog, parseResults);
        records.AddRange(statements.Select(item => Bind(catalog, item.SourcePath, item.Statement, item.Variables, item.WithinFunction, item.DefaultNullable, item.IncorrectSetOptions)));
    }

    private static bool? DefaultNullable(DatabaseCatalog catalog, Dictionary<TSqlStatement, AnsiNullDfltSetting> settings, TSqlStatement statement)
    {
        if (statement is not CreateTableStatement table)
        {
            return null;
        }

        return settings.TryGetValue(table, out var setting)
            ? AnsiNullDfltFlowResolver.DefaultNullable(setting, catalog.IsAnsiNullDefaultOn, table.SchemaObjectName.BaseIdentifier.Value.StartsWith('#'))
            : true;
    }

    private static void Register(DatabaseCatalog catalog, ViewStatementBody view)
    {
        var name = view.SchemaObjectName;
        var qualified = $"{name.SchemaIdentifier?.Value ?? "dbo"}.{name.BaseIdentifier.Value}";
        var tokens = view.ScriptTokenStream;
        var text = string.Concat(Enumerable.Range(view.FirstTokenIndex, view.LastTokenIndex - view.FirstTokenIndex + 1)
            .Select(index => tokens[index].Text));
        catalog.AddViewDefinitionText(qualified, text);
        var columns = view.Columns.Count > 0
            ? view.Columns.Select(column => (string?)column.Value).ToList()
            : (view.SelectStatement.QueryExpression as QuerySpecification)?.SelectElements
                .Select(element => element is SelectScalarExpression scalar
                    ? scalar.ColumnName?.Value ?? (scalar.Expression as ColumnReferenceExpression)?.MultiPartIdentifier?.Identifiers[^1].Value
                    : null)
                .ToList();
        if (columns is not null && columns.All(column => column is not null))
        {
            catalog.AddViewCompiledColumns(qualified, [.. columns.OfType<string>()]);
        }
    }

    private static Dictionary<string, SqlType> Resolve(DatabaseCatalog catalog, Dictionary<string, DataTypeReference> declared)
    {
        var types = new Dictionary<string, SqlType>(StringComparer.OrdinalIgnoreCase);
        foreach (var (name, reference) in declared)
        {
            if (SqlTypeReferenceResolver.Resolve(reference, columnCollation: null, catalog.TypeAliases, unsizedStringOrBinaryDefaultLength: 1) is { } type)
            {
                types[name] = type;
            }
        }

        return types;
    }

    private static BoundPipelineRecord Bind(DatabaseCatalog catalog, string sourcePath, TSqlStatement statement, Dictionary<string, DataTypeReference> variables, bool withinFunction, bool? defaultNullable, IReadOnlyList<string> incorrectSetOptions)
    {
        var (outcome, detail) = Attempt(catalog, statement, Resolve(catalog, variables), withinFunction, defaultNullable, incorrectSetOptions);
        return new BoundPipelineRecord(sourcePath, statement.StartLine, outcome, detail);
    }

    private static (BoundPipelineOutcome Outcome, string Detail) Attempt(DatabaseCatalog catalog, TSqlStatement statement, Dictionary<string, SqlType> variables, bool withinFunction, bool? defaultNullable, IReadOnlyList<string> incorrectSetOptions)
    {
        BindSession? session = null;
        try
        {
            session = BindSession.For(catalog);
            if (statement is not SelectStatement select)
            {
                new DdlStatementBinder(session, catalog.IdentifierComparer) 
                {
                    AnsiNullDefaultOn = defaultNullable,
                    IncorrectSetOptions = incorrectSetOptions,
                    DataSpaces = catalog.DataSpaces,
                }.Bind(statement);
                return (BoundPipelineOutcome.Bound, string.Empty);
            }

            var binder = new SelectBinder(session) { WithinFunction = withinFunction };
            var tree = new QueryTreeBuilder(session, binder.Arena, variables) { InViewOrFunctionDefinition = withinFunction }.Build(select);
            binder.Bind(tree);
            binder.PrepareForOptimization(tree);
            return (BoundPipelineOutcome.Bound, Normalize(session, tree));
        }
        catch (NotSupportedException unsupported)
        {
            var before = Numbers(session);
            return (BoundPipelineOutcome.Unsupported, before.Length == 0 ? unsupported.Message : $"{unsupported.Message} (after errors {before})");
        }
        catch (EngineErrorException raised)
        {
            var numbers = Numbers(session);
            return (BoundPipelineOutcome.Error, numbers.Length == 0 ? raised.Number.ToString(System.Globalization.CultureInfo.InvariantCulture) : numbers);
        }
#pragma warning disable CA1031
        catch (Exception defect)
#pragma warning restore CA1031
        {
            return (BoundPipelineOutcome.Defect, $"{defect.GetType().Name}: {defect.Message}");
        }
    }

    private static string Normalize(BindSession session, BoundExpression tree)
    {
        try
        {
            new CatalogNormalizer(session).Normalize(tree);
            return string.Empty;
        }
        catch (NotSupportedException unsupported)
        {
            return $"normalization: {unsupported.Message}";
        }
    }

    private static string Numbers(BindSession? session) =>
        session is null ? string.Empty : string.Join(",", session.Errors.Raised.Select(raised => raised.Number));

    private sealed class Collector : TSqlFragmentVisitor
    {
        private Dictionary<string, DataTypeReference> variables = new(StringComparer.OrdinalIgnoreCase);

        public List<(TSqlStatement Statement, Dictionary<string, DataTypeReference> Variables)> Statements { get; } = [];

        public List<ViewStatementBody> Views { get; } = [];

        public override void Visit(TSqlBatch node) => variables = new(StringComparer.OrdinalIgnoreCase);

        public override void Visit(DeclareVariableElement node) => variables[node.VariableName.Value] = node.DataType;

        public override void Visit(ProcedureParameter node) => variables[node.VariableName.Value] = node.DataType;

        public List<TSqlFragment> Functions { get; } = [];

        public bool Encloses(TSqlFragment statement) => Functions.Exists(function =>
            statement.StartOffset >= function.StartOffset && statement.StartOffset < function.StartOffset + function.FragmentLength);

        public override void Visit(CreateFunctionStatement node) => Functions.Add(node);

        public override void Visit(AlterFunctionStatement node) => Functions.Add(node);

        public override void Visit(CreateOrAlterFunctionStatement node) => Functions.Add(node);

        public override void Visit(SelectStatement node) => Statements.Add((node, variables));

        public override void Visit(CreateTableStatement node) => Statements.Add((node, variables));

        public override void Visit(CreateIndexStatement node) => Statements.Add((node, variables));

        public override void Visit(AlterIndexStatement node) => Statements.Add((node, variables));

        public override void Visit(AlterTableAddTableElementStatement node) => Statements.Add((node, variables));

        public override void Visit(CreateViewStatement node) => Views.Add(node);

        public override void Visit(CreateOrAlterViewStatement node) => Views.Add(node);

        public override void Visit(AlterViewStatement node) => Views.Add(node);
    }
}
