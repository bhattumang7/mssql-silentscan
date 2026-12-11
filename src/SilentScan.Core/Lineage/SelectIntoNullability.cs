using Microsoft.SqlServer.TransactSql.ScriptDom;
using SilentScan.Core.Catalog;

namespace SilentScan.Core.Lineage;

internal sealed class SelectIntoNullability(
    DatabaseCatalog catalog, string? scope, Func<QueryExpression, IReadOnlyList<ResolvedColumn>> resolve)
{
    private static readonly HashSet<string> NeverNullFunctions = new(StringComparer.OrdinalIgnoreCase)
    {
        "CURRENT_REQUEST_ID", "GETDATE", "GETUTCDATE", "HOST_ID",
        "MIN_ACTIVE_ROWVERSION", "PI", "ROWCOUNT_BIG", "SYSDATETIME",
        "SYSDATETIMEOFFSET", "SYSUTCDATETIME",
    };

    private static readonly HashSet<string> ConcatenationFunctions = new(StringComparer.OrdinalIgnoreCase)
    {
        "CONCAT", "CONCAT_WS",
    };

    private static readonly HashSet<string> NullOnlyFromArgumentsFunctions = new(StringComparer.OrdinalIgnoreCase)
    {
        "CEILING", "DATEFROMPARTS", "FLOOR", "GREATEST", "LEAST", "RADIANS", "ROUND", "SIGN",
    };

    private static readonly HashSet<string> NeverNullGlobalVariables = new(StringComparer.OrdinalIgnoreCase)
    {
        "@@CONNECTIONS", "@@CPU_BUSY", "@@CURSOR_ROWS", "@@DBTS", "@@ERROR",
        "@@FETCH_STATUS", "@@IDLE", "@@IO_BUSY", "@@LANGID", "@@LOCK_TIMEOUT",
        "@@MAX_CONNECTIONS", "@@MAX_PRECISION", "@@MICROSOFTVERSION", "@@NESTLEVEL", "@@OPTIONS",
        "@@PACKET_ERRORS", "@@PACK_RECEIVED", "@@PACK_SENT", "@@PROCID", "@@ROWCOUNT",
        "@@SPID", "@@TEXTSIZE", "@@TIMETICKS", "@@TOTAL_ERRORS", "@@TOTAL_READ",
        "@@TOTAL_WRITE", "@@TRANCOUNT",
    };

    public Dictionary<string, bool> ByColumnName(QueryExpression query, IReadOnlyList<ResolvedColumn> resolved)
    {
        var nullability = new Dictionary<string, bool>(catalog.IdentifierComparer);
        foreach (var column in resolved)
        {
            nullability.TryAdd(column.Name, CanBeNull(column.Provenance));
        }

        if (query is not QuerySpecification specification)
        {
            return nullability;
        }

        foreach (var element in specification.SelectElements.OfType<SelectScalarExpression>())
        {
            var name = element.ColumnName?.Value
                ?? (element.Expression as ColumnReferenceExpression)?.MultiPartIdentifier.Identifiers[^1].Value;
            if (name is not null && IsNeverNull(element.Expression, specification))
            {
                nullability[name] = false;
            }
        }

        return nullability;
    }

    private bool CanBeNull(ColumnProvenance provenance) => provenance switch
    {
        ColumnProvenance.BaseColumn column => column.IsNullableSide
            || (catalog.Find(column.TableQualifiedName, scope)?.FindColumn(column.ColumnName, catalog.IdentifierComparer)?.IsNullable ?? true),
        ColumnProvenance.Union union => union.Branches.Any(CanBeNull),
        _ => true,
    };

    private bool IsNeverNull(ScalarExpression? expression, QuerySpecification source) => expression switch
    {
        NullLiteral => false,
        Literal => true,
        IdentityFunctionCall => true,
        ParenthesisExpression parenthesis => IsNeverNull(parenthesis.Expression, source),
        ColumnReferenceExpression column => IsNeverNullColumn(column, source),
        GlobalVariableExpression variable => NeverNullGlobalVariables.Contains(variable.Name),
        ParameterlessCall call => call.ParameterlessCallType == ParameterlessCallType.CurrentTimestamp,
        UnaryExpression { UnaryExpressionType: UnaryExpressionType.Negative } negation => negation.Expression is Literal and not NullLiteral,
        UnaryExpression unary => IsNeverNull(unary.Expression, source),
        BinaryExpression { BinaryExpressionType: BinaryExpressionType.Add } sum =>
            IsNeverNullString(sum.FirstExpression, source) && IsNeverNullString(sum.SecondExpression, source),
        FunctionCall { CallTarget: null, FunctionName.Value: var function }
            when NeverNullFunctions.Contains(function) || ConcatenationFunctions.Contains(function) => true,
        FunctionCall { CallTarget: null, FunctionName.Value: var function } call
            when NullOnlyFromArgumentsFunctions.Contains(function) => AreNeverNull(call.Parameters, source),
        FunctionCall { FunctionName.Value: var function, Parameters: [var checkedValue, var replacement] }
            when string.Equals(function, "ISNULL", StringComparison.OrdinalIgnoreCase) =>
            IsNeverNull(replacement, source) || IsNeverNull(checkedValue, source),
        SearchedCaseExpression searched => AreNeverNull([.. searched.WhenClauses.Select(w => w.ThenExpression), searched.ElseExpression], source),
        SimpleCaseExpression simple => AreNeverNull([.. simple.WhenClauses.Select(w => w.ThenExpression), simple.ElseExpression], source),
        IIfCall choice => AreNeverNull([choice.ThenExpression, choice.ElseExpression], source),
        _ => false,
    };

    private bool AreNeverNull(IEnumerable<ScalarExpression?> results, QuerySpecification source) =>
        results.All(result => IsNeverNull(result, source));

    private bool IsNeverNullString(ScalarExpression expression, QuerySpecification source) =>
        IsNeverNull(expression, source) && IsString(expression, source);

    private bool IsString(ScalarExpression expression, QuerySpecification source) => expression switch
    {
        StringLiteral => true,
        ParenthesisExpression parenthesis => IsString(parenthesis.Expression, source),
        ColumnReferenceExpression column => ResolveSourceColumn(column, source) is { } resolved
            && ColumnProvenanceAnalysis.TryGetScalarType(resolved.Provenance) is { IsStringFamily: true },
        BinaryExpression sum => IsString(sum.FirstExpression, source) && IsString(sum.SecondExpression, source),
        FunctionCall { FunctionName.Value: var function, Parameters: [var checkedValue, var replacement] }
            when string.Equals(function, "ISNULL", StringComparison.OrdinalIgnoreCase) =>
            IsString(checkedValue is NullLiteral ? replacement : checkedValue, source),
        FunctionCall { FunctionName.Value: var function } => ConcatenationFunctions.Contains(function),
        _ => false,
    };

    private bool IsNeverNullColumn(ColumnReferenceExpression column, QuerySpecification source) =>
        ResolveSourceColumn(column, source) is { } resolved && !CanBeNull(resolved.Provenance);

    private ResolvedColumn? ResolveSourceColumn(ColumnReferenceExpression column, QuerySpecification source)
    {
        var probe = new QuerySpecification { FromClause = source.FromClause, GroupByClause = source.GroupByClause };
        probe.SelectElements.Add(new SelectScalarExpression { Expression = column });
        return resolve(probe) is [var resolved] ? resolved : null;
    }
}
