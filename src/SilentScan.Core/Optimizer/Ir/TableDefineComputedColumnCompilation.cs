using Microsoft.SqlServer.TransactSql.ScriptDom;
using SilentScan.Core.Catalog;
using SilentScan.Core.Parsing;
using SilentScan.Core.TypeInference;

namespace SilentScan.Core.Optimizer.Ir;

public sealed class TableDefineComputedColumnCompilation(
    DdlStatementBinder binder,
    StringComparer names,
    TableDefineState state)
{
    private const string SourceSchema = "dbo";

    private const string SourceTable = "computed_source";

    private const int ComputedOnComputed = 1759;

    private const int DuplicateColumn = 2705;

    private const int PersistedPlanState = 0xa;

    private static readonly HashSet<string> Aggregates = new(StringComparer.OrdinalIgnoreCase)
    {
        "APPROX_COUNT_DISTINCT", "AVG", "CHECKSUM_AGG", "COUNT", "COUNT_BIG", "GROUPING", "GROUPING_ID", "MAX", "MIN",
        "STDEV", "STDEVP", "STRING_AGG", "SUM", "VAR", "VARP",
    };

    private static readonly HashSet<string> DatePartFunctions = new(StringComparer.OrdinalIgnoreCase)
    {
        "DATEADD", "DATEDIFF", "DATEDIFF_BIG", "DATENAME", "DATEPART", "DATETRUNC", "DATE_BUCKET",
    };

    public void Compile(IReadOnlyList<(ColumnDefinition Column, int ColumnId)> computed, HashSet<string> declared)
    {
        ArgumentNullException.ThrowIfNull(computed);
        ArgumentNullException.ThrowIfNull(declared);
        foreach (var (column, columnId) in computed)
        {
            CompileColumn(column, columnId, computed, declared);
        }
    }

    private void CompileColumn(
        ColumnDefinition column,
        int columnId,
        IReadOnlyList<(ColumnDefinition Column, int ColumnId)> computed,
        HashSet<string> declared)
    {
        var name = column.ColumnIdentifier.Value;
        if (!declared.Add(name))
        {
            throw binder.Raise(DuplicateColumn, 2, name, state.TableName);
        }

        var expression = column.ComputedColumnExpression;
        var parts = ExpressionParts.Of(expression);
        CheckShape(parts);
        var referenced = ReferencedNames(parts);
        var targets = computed
            .Where(other => referenced.Exists(reference => names.Equals(reference, other.Column.ColumnIdentifier.Value)))
            .OrderBy(other => other.ColumnId)
            .ToList();
        var allKnown = referenced.TrueForAll(reference =>
            state.FindColumn(reference, names) is not null
            || targets.Exists(other => names.Equals(reference, other.Column.ColumnIdentifier.Value)));
        if (allKnown && targets.Exists(other => other.ColumnId >= columnId))
        {
            throw ComputedReference(targets[0].Column);
        }

        if (!state.Columns.Any(other => !other.Computed))
        {
            throw DdlStatementBinder.NotPorted("TableWithoutDataColumn");
        }

        var type = Bind(expression);
        if (targets.Count > 0)
        {
            throw ComputedReference(targets[0].Column);
        }

        if (column.IsPersisted && parts.MayBeNondeterministic)
        {
            throw DdlStatementBinder.NotPorted("PersistedDeterminism");
        }

        var sqlType = SqlTypeInfo.ToSqlType(type, word => CollationWords.TryGetName(word, out var collation) && collation is not null ? new Collation(collation) : null)
            ?? throw DdlStatementBinder.NotPorted("ComputedColumnType");
        var defined = new DefinedColumn
        {
            Name = name,
            ColumnId = columnId,
            Type = type,
            SqlType = sqlType,
            Computed = true,
            Persisted = column.IsPersisted,
            NullabilityUnknown = referenced.Exists(reference => state.FindColumn(reference, names) is { NullabilityUnknown: true }),
        };
        if (column.Constraints.OfType<NullableConstraintDefinition>().Any(constraint => !constraint.Nullable))
        {
            defined.ForceNotNull();
        }

        if (column.IsPersisted)
        {
            state.PlanState = PersistedPlanState;
        }

        state.AddColumn(defined);
    }

    private static void CheckShape(ExpressionParts parts)
    {
        if (parts.HasSubquery)
        {
            throw DdlStatementBinder.NotPorted("ConstraintExpressionParse");
        }

        if (parts.Calls.Exists(call => call.OverClause is not null || (call.CallTarget is null && Aggregates.Contains(call.FunctionName.Value))))
        {
            throw DdlStatementBinder.NotPorted("ComputedColumnAggregate");
        }

        if (parts.Calls.Exists(call => call.CallTarget is not null))
        {
            throw DdlStatementBinder.NotPorted("ComputedColumnUserFunction");
        }

        if (parts.References.Exists(reference => reference is not { ColumnType: ColumnType.Regular, MultiPartIdentifier.Count: 1 }))
        {
            throw DdlStatementBinder.NotPorted("ComputedColumnReference");
        }
    }

    private static List<string> ReferencedNames(ExpressionParts parts)
    {
        var dateParts = parts.Calls
            .Where(call => DatePartFunctions.Contains(call.FunctionName.Value) && call.Parameters.Count > 0)
            .Select(call => call.Parameters[0])
            .ToHashSet();
        return parts.References
            .Where(reference => !dateParts.Contains(reference))
            .Select(reference => reference.MultiPartIdentifier.Identifiers[0].Value)
            .ToList();
    }

    private EngineErrorException ComputedReference(ColumnDefinition referenced) =>
        binder.Raise(ComputedOnComputed, 0, referenced.ColumnIdentifier.Value, state.TableName);

    private TypeInfo Bind(ScalarExpression expression)
    {
        var tokens = expression.ScriptTokenStream;
        var text = string.Concat(Enumerable.Range(expression.FirstTokenIndex, expression.LastTokenIndex - expression.FirstTokenIndex + 1)
            .Select(index => tokens[index].Text));
        var catalog = new DatabaseCatalog { DefaultCollation = new Collation(binder.DatabaseCollationName) };
        var columns = state.Columns
            .Select(column => new CatalogColumn(column.Name, column.SqlType, !column.NotNullable, column.Identity, false, false))
            .ToList();
        catalog.AddOrReplace(new CatalogTable(SourceSchema, SourceTable, CatalogTableKind.Table, columns, [], string.Empty, 0));
        var parsed = SqlScriptParser.ParseText(string.Empty, $"SELECT {text} FROM [{SourceSchema}].[{SourceTable}];");
        return parsed is { Errors.Count: 0, Fragment: TSqlScript { Batches: [{ Statements: [SelectStatement select] }] } }
            ? binder.BindSelected(select, catalog)
            : throw DdlStatementBinder.NotPorted("ComputedColumnParse");
    }

    private sealed class ExpressionParts : TSqlFragmentVisitor
    {
        public List<FunctionCall> Calls { get; } = [];

        public List<ColumnReferenceExpression> References { get; } = [];

        public bool HasSubquery { get; private set; }

        public bool MayBeNondeterministic { get; private set; }

        public static ExpressionParts Of(TSqlFragment expression)
        {
            var parts = new ExpressionParts();
            expression.Accept(parts);
            return parts;
        }

        public override void Visit(FunctionCall node)
        {
            Calls.Add(node);
            MayBeNondeterministic = true;
        }

        public override void Visit(ColumnReferenceExpression node) => References.Add(node);

        public override void Visit(QuerySpecification node) => HasSubquery = true;

        public override void Visit(ParameterlessCall node) => MayBeNondeterministic = true;

        public override void Visit(GlobalVariableExpression node) => MayBeNondeterministic = true;

        public override void Visit(CastCall node) => MayBeNondeterministic = true;

        public override void Visit(ConvertCall node) => MayBeNondeterministic = true;

        public override void Visit(TryCastCall node) => MayBeNondeterministic = true;

        public override void Visit(TryConvertCall node) => MayBeNondeterministic = true;

        public override void Visit(ParseCall node) => MayBeNondeterministic = true;

        public override void Visit(TryParseCall node) => MayBeNondeterministic = true;

        public override void Visit(AtTimeZoneCall node) => MayBeNondeterministic = true;

        public override void Visit(NextValueForExpression node) => MayBeNondeterministic = true;
    }
}
