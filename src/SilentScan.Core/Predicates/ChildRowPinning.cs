using Microsoft.SqlServer.TransactSql.ScriptDom;
using SilentScan.Core.Catalog;
using SilentScan.Core.Lineage;
using SilentScan.Core.Rules;
using SilentScan.Core.TypeInference;

namespace SilentScan.Core.Predicates;

internal sealed class ChildRowPinning(string sourcePath, DatabaseCatalog catalog)
{
    private const string DeterministicCell = "1";

    private const string NullSubstitute = "ISNULL";

    private readonly DirectColumnResolver directColumns = new(catalog);

    public sealed record Context(
        string ChildAlias, SqlType? KeyType, ScopeChain ScopeChain, IReadOnlyDictionary<string, SqlType?> VariableTypes,
        bool NeedsAChildColumn);

    public bool Pins(ScalarExpression first, ScalarExpression second, Func<ScalarExpression, bool> standsForTheKey, Context context) =>
        PinsFrom(first, second, standsForTheKey, context) || PinsFrom(second, first, standsForTheKey, context);

    private bool PinsFrom(
        ScalarExpression referencedSide, ScalarExpression childSide, Func<ScalarExpression, bool> standsForTheKey, Context context) =>
        standsForTheKey(referencedSide)
        && IsChildRowOnly(childSide, context)
        && (!context.NeedsAChildColumn || ColumnsOf(childSide).Exists(c => IsColumnOfTheChild(c, context)))
        && KeyEqualityPreservation.Holds(context.KeyType, ComparedType(childSide, context));

    public static bool ValueKeepsKeyEquality(SqlType? keyType, ScalarExpression value, IReadOnlyDictionary<string, SqlType?> variableTypes)
    {
        var valueType = value switch
        {
            Literal literal => LiteralTypeResolver.Resolve(literal),
            VariableReference variable => variableTypes.GetValueOrDefault(variable.Name),
            _ => null,
        };

        return keyType is null || valueType is null || !KeyEqualityPreservation.ComparisonMergesKeys(keyType, valueType);
    }

    private SqlType? ComparedType(ScalarExpression expression, Context context)
    {
        var type = ResolveType(expression, context);
        return type is { IsStringFamily: true, Collation: null }
            && context.KeyType?.Collation is { } keyCollation
            && ColumnsOf(expression).TrueForAll(column => ResolveType(column, context) is not { IsStringFamily: true } columnType
                || string.Equals(columnType.Collation?.Name, keyCollation.Name, StringComparison.OrdinalIgnoreCase))
            ? type with { Collation = keyCollation }
            : type;
    }

    private SqlType? ResolveType(ScalarExpression expression, Context context) =>
        ScalarExpressionResolver.ResolveScalarType(
            expression, context.ScopeChain, sourcePath,
            new ScalarExpressionResolver.ScalarTypeContext(Ledger: null, TypeAliases: null, Catalog: catalog, Variables: context.VariableTypes));

    private static List<ColumnReferenceExpression> ColumnsOf(ScalarExpression expression)
    {
        var collector = new ColumnAliasHelpers.RawColumnReferenceCollector();
        expression.Accept(collector);
        return [.. collector.References.Where(r => r.MultiPartIdentifier is { Identifiers.Count: > 0 })];
    }

    private bool IsColumnOfTheChild(ColumnReferenceExpression column, Context context) =>
        directColumns.Resolve(column, context.ScopeChain) is { } direct && directColumns.SameAlias(direct.Alias, context.ChildAlias);

    private static bool IsColumnOfAnOuterQuery(ColumnReferenceExpression column, ScopeChain scopeChain) =>
        column.MultiPartIdentifier is { Identifiers: { Count: >= 2 } identifiers }
        && !scopeChain[0].ByAlias.ContainsKey(identifiers[^2].Value)
        && scopeChain.Skip(1).Any(scope => scope.ByAlias.ContainsKey(identifiers[^2].Value));

    private bool IsChildRowOnly(ScalarExpression expression, Context context) => expression switch
    {
        PrimaryExpression { Collation: not null } => false,
        Literal or VariableReference => true,
        ColumnReferenceExpression column => IsColumnOfTheChild(column, context) || IsColumnOfAnOuterQuery(column, context.ScopeChain),
        _ => Operands(expression) is { } operands && operands.All(operand => IsChildRowOnly(operand, context)),
    };

    private static IEnumerable<ScalarExpression>? Operands(ScalarExpression expression) => expression switch
    {
        ParenthesisExpression parenthesis => [parenthesis.Expression],
        UnaryExpression unary => [unary.Expression],
        BinaryExpression binary => [binary.FirstExpression, binary.SecondExpression],
        CastCall cast => [cast.Parameter],
        TryCastCall tryCast => [tryCast.Parameter],
        ConvertCall convert => WithStyle(convert.Parameter, convert.Style),
        TryConvertCall tryConvert => WithStyle(tryConvert.Parameter, tryConvert.Style),
        CoalesceExpression coalesce => coalesce.Expressions,
        NullIfExpression nullIf => [nullIf.FirstExpression, nullIf.SecondExpression],
        FunctionCall call when IsDeterministicBuiltin(call) => call.Parameters,
        _ => null,
    };

    private static IEnumerable<ScalarExpression> WithStyle(ScalarExpression parameter, ScalarExpression? style) =>
        style is null ? [parameter] : [parameter, style];

    private static bool IsDeterministicBuiltin(FunctionCall call)
    {
        if (call.CallTarget is not null || call.OverClause is not null || call.UniqueRowFilter != UniqueRowFilter.NotSpecified)
        {
            return false;
        }

        var name = call.FunctionName.Value;
        if (string.Equals(name, NullSubstitute, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        var cells = BuiltinMatrix.Instance.ForFunction(name).Concat(BuiltinMatrix.Latest.ForFunction(name))
            .Where(cell => !cell.Deterministic.StartsWith(BuiltinMatrix.ErrorPrefix, StringComparison.Ordinal))
            .ToList();
        return cells.Count > 0 && cells.All(cell => cell.Deterministic == DeterministicCell);
    }
}
