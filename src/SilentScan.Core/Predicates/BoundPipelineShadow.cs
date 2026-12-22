using Microsoft.SqlServer.TransactSql.ScriptDom;
using SilentScan.Core.Catalog;
using SilentScan.Core.Optimizer.Algebrizer;
using SilentScan.Core.Optimizer.Ir;
using SilentScan.Core.Optimizer.Ir.Normalization;
using SilentScan.Core.Parsing;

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
    private readonly List<BoundPipelineRecord> records = [];

    public IReadOnlyList<BoundPipelineRecord> Records => records;

    public void Run(IReadOnlyList<SqlParseResult> parseResults, DatabaseCatalog scanned)
    {
        ArgumentNullException.ThrowIfNull(parseResults);
        ArgumentNullException.ThrowIfNull(scanned);
        var catalog = CatalogBuilder.Build(parseResults);
        catalog.DefaultCollation = scanned.DefaultCollation;
        var statements = new List<(string SourcePath, SelectStatement Statement)>();
        foreach (var parsed in parseResults)
        {
            var collector = new Collector();
            parsed.Fragment.Accept(collector);
            statements.AddRange(collector.Statements.Select(statement => (parsed.SourcePath, statement)));
            foreach (var view in collector.Views)
            {
                Register(catalog, view);
            }
        }

        ScriptViewColumns.Fill(catalog, parseResults);
        records.AddRange(statements.Select(item => Bind(catalog, item.SourcePath, item.Statement)));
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

    private static BoundPipelineRecord Bind(DatabaseCatalog catalog, string sourcePath, SelectStatement statement)
    {
        var (outcome, detail) = Attempt(catalog, statement);
        return new BoundPipelineRecord(sourcePath, statement.StartLine, outcome, detail);
    }

    private static (BoundPipelineOutcome Outcome, string Detail) Attempt(DatabaseCatalog catalog, SelectStatement statement)
    {
        BindSession? session = null;
        try
        {
            session = BindSession.For(catalog);
            var binder = new SelectBinder(session);
            var tree = new QueryTreeBuilder(session, binder.Arena).Build(statement);
            binder.Bind(tree);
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
        public List<SelectStatement> Statements { get; } = [];

        public List<ViewStatementBody> Views { get; } = [];

        public override void Visit(SelectStatement node) => Statements.Add(node);

        public override void Visit(CreateViewStatement node) => Views.Add(node);

        public override void Visit(CreateOrAlterViewStatement node) => Views.Add(node);

        public override void Visit(AlterViewStatement node) => Views.Add(node);
    }
}
