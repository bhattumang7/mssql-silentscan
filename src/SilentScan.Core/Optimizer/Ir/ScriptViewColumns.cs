using Microsoft.SqlServer.TransactSql.ScriptDom;
using SilentScan.Core.Catalog;
using SilentScan.Core.Optimizer.Algebrizer;
using SilentScan.Core.Optimizer.Ir.Operators;
using SilentScan.Core.Parsing;
using SilentScan.Core.TypeInference;

namespace SilentScan.Core.Optimizer.Ir;

public static class ScriptViewColumns
{
    private const byte NotNullFlag = 1;

    public static void Fill(DatabaseCatalog catalog, IReadOnlyList<SqlParseResult> scripts)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        ArgumentNullException.ThrowIfNull(scripts);
        var definitions = scripts.Select(script => Definitions.Of(script, catalog.IdentifierComparer)).ToList();
        for (var index = 0; index < scripts.Count; index++)
        {
            var elsewhere = definitions.Where((_, other) => other != index).ToList();
            var derived = new Dictionary<string, (string Text, IReadOnlyList<CatalogColumn> Columns)>(catalog.IdentifierComparer);
            foreach (var view in definitions[index].Views)
            {
                var name = Qualified(view.SchemaObjectName);
                derived.Remove(name);
                var referenced = References.Of(view.SelectStatement).Append(name);
                if (elsewhere.Any(other => other.Renames || referenced.Any(other.Names.Contains)))
                {
                    continue;
                }

                if (Derive(catalog, scripts[index], view, derived) is { } columns)
                {
                    derived[name] = (Text(view, view.FirstTokenIndex, view.LastTokenIndex), columns);
                }
            }

            foreach (var (name, view) in derived)
            {
                catalog.AddViewStoredColumns(name, view.Columns);
            }
        }
    }

    private static List<CatalogColumn>? Derive(
        DatabaseCatalog catalog,
        SqlParseResult script,
        ViewStatementBody view,
        Dictionary<string, (string Text, IReadOnlyList<CatalogColumn> Columns)> earlier)
    {
        var parsed = SqlScriptParser.ParseText(script.SourcePath, Text(view, 0, view.FirstTokenIndex - 1));
        if (parsed.Errors.Count > 0)
        {
            return null;
        }

        var before = CatalogBuilder.Build([parsed]);
        before.DefaultCollation = catalog.DefaultCollation;
        foreach (var (name, known) in earlier)
        {
            before.AddViewDefinitionText(name, known.Text);
            before.AddViewStoredColumns(name, known.Columns);
        }

        try
        {
            var session = BindSession.For(before);
            var binder = new SelectBinder(session);
            var tree = new QueryTreeBuilder(session, binder.Arena) { InViewOrFunctionDefinition = true }.Build(view.SelectStatement);
            var outputs = binder.Bind(tree);
            var flags = binder.OutputColumnFlags(((RelationalOperator)tree.Operator).NameSpace!);
            return Columns(before, view, outputs, flags);
        }
        catch (NotSupportedException)
        {
            return null;
        }
        catch (EngineErrorException)
        {
            return null;
        }
    }

    private static List<CatalogColumn>? Columns(
        DatabaseCatalog catalog,
        ViewStatementBody view,
        IReadOnlyList<BoundOutputColumn> outputs,
        IReadOnlyList<(bool Identity, bool Filestream)> flags)
    {
        var names = view.Columns.Count > 0 ? [.. view.Columns.Select(column => column.Value)] : outputs.Select(output => output.Name).ToList();
        if (names.Count != outputs.Count || names.Any(string.IsNullOrEmpty) || names.Distinct(catalog.IdentifierComparer).Count() != names.Count)
        {
            return null;
        }

        var columns = new List<CatalogColumn>();
        for (var index = 0; index < outputs.Count; index++)
        {
            var bound = outputs[index].Type;
            var type = SqlTypeInfo.ToSqlType(bound, word => CollationWords.TryGetName(word, out var collation) ? new Collation(collation!) : null);
            if (type is null)
            {
                return null;
            }

            var column = new CatalogColumn(names[index], type, (bound.Flags & NotNullFlag) == 0, flags[index].Identity, false, false)
            {
                IsFilestream = flags[index].Filestream,
            };
            if (!TypeInfoEquality.IsEqual(new ScannedColumn(catalog, column, index).Type(), bound, true, true, true))
            {
                return null;
            }

            columns.Add(column);
        }

        return columns;
    }

    private static string Text(TSqlFragment fragment, int first, int last)
    {
        var tokens = fragment.ScriptTokenStream;
        return string.Concat(Enumerable.Range(first, Math.Max(0, last - first + 1)).Select(index => tokens[index].Text));
    }

    private static string Qualified(SchemaObjectName name) => $"{name.SchemaIdentifier?.Value ?? "dbo"}.{name.BaseIdentifier.Value}";

    private sealed class References : TSqlFragmentVisitor
    {
        private readonly List<string> names = [];

        public static List<string> Of(TSqlFragment fragment)
        {
            var visitor = new References();
            fragment.Accept(visitor);
            return visitor.names;
        }

        public override void Visit(NamedTableReference node) => names.Add(Qualified(node.SchemaObject));
    }

    private sealed class Definitions(IEqualityComparer<string> comparer) : TSqlFragmentVisitor
    {
        public HashSet<string> Names { get; } = new(comparer);

        public List<ViewStatementBody> Views { get; } = [];

        public bool Renames { get; private set; }

        public static Definitions Of(SqlParseResult script, IEqualityComparer<string> comparer)
        {
            var visitor = new Definitions(comparer);
            script.Fragment.Accept(visitor);
            return visitor;
        }

        public override void Visit(CreateTableStatement node) => Add(node.SchemaObjectName);

        public override void Visit(AlterTableStatement node) => Add(node.SchemaObjectName);

        public override void Visit(CreateSynonymStatement node) => Add(node.Name);

        public override void Visit(SelectStatement node) => Add(node.Into);

        public override void Visit(DropTableStatement node) => AddAll(node.Objects);

        public override void Visit(DropViewStatement node) => AddAll(node.Objects);

        public override void Visit(CreateViewStatement node) => AddView(node);

        public override void Visit(CreateOrAlterViewStatement node) => AddView(node);

        public override void Visit(AlterViewStatement node) => AddView(node);

        public override void Visit(ProcedureReference node) =>
            Renames |= string.Equals(node.Name?.BaseIdentifier.Value, "sp_rename", StringComparison.OrdinalIgnoreCase);

        private void AddView(ViewStatementBody view)
        {
            Views.Add(view);
            Add(view.SchemaObjectName);
        }

        private void AddAll(IEnumerable<SchemaObjectName> names)
        {
            foreach (var name in names)
            {
                Add(name);
            }
        }

        private void Add(SchemaObjectName? name)
        {
            if (name is not null)
            {
                Names.Add(Qualified(name));
            }
        }
    }
}
