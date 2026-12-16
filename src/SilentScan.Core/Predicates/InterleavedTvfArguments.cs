using Microsoft.SqlServer.TransactSql.ScriptDom;
using SilentScan.Core.Catalog;
using SilentScan.Core.Common;

namespace SilentScan.Core.Predicates;

internal static class InterleavedTvfArguments
{
    private static readonly HashSet<string> ConditionalFunctions = new(StringComparer.OrdinalIgnoreCase)
    {
        "ISNULL",
        "CHOOSE",
    };

    private static readonly HashSet<string> OperandlessFunctions = new(StringComparer.OrdinalIgnoreCase)
    {
        "NEWID",
        "HOST_NAME",
        "APP_NAME",
        "ORIGINAL_LOGIN",
        "CURRENT_REQUEST_ID",
        "HOST_ID",
        "CURRENT_TIMEZONE",
        "ROWCOUNT_BIG",
    };

    private static readonly HashSet<string> RuntimeGlobals = new(StringComparer.OrdinalIgnoreCase)
    {
        "@@VERSION",
        "@@ERROR",
        "@@IDENTITY",
        "@@FETCH_STATUS",
        "@@LANGUAGE",
        "@@LANGID",
        "@@NESTLEVEL",
        "@@MAX_CONNECTIONS",
        "@@OPTIONS",
        "@@TEXTSIZE",
        "@@LOCK_TIMEOUT",
        "@@PROCID",
        "@@CONNECTIONS",
        "@@CPU_BUSY",
        "@@IDLE",
        "@@IO_BUSY",
        "@@PACK_RECEIVED",
        "@@PACK_SENT",
        "@@PACKET_ERRORS",
        "@@TIMETICKS",
        "@@TOTAL_ERRORS",
        "@@TOTAL_READ",
        "@@TOTAL_WRITE",
        "@@SERVICENAME",
        "@@DBTS",
        "@@MICROSOFTVERSION",
        "@@CURSOR_ROWS",
        "@@SPID",
        "@@ROWCOUNT",
        "@@TRANCOUNT",
        "@@SERVERNAME",
    };

    public static string? FirstBlocker(IEnumerable<ScalarExpression> arguments, StatementOptimizerModel model, DatabaseCatalog catalog)
    {
        foreach (var argument in arguments)
        {
            if (BlockerOf(argument, model, catalog) is { } blocker)
            {
                return blocker;
            }
        }

        return null;
    }

    private static string? BlockerOf(ScalarExpression? expression, StatementOptimizerModel model, DatabaseCatalog catalog)
    {
        switch (expression)
        {
            case null:
                return null;
            case ParenthesisExpression parenthesis:
                return BlockerOf(parenthesis.Expression, model, catalog);
            case ScalarSubquery:
                return "the argument contains a subquery, which interleaved execution cannot evaluate before planning";
            case ColumnReferenceExpression:
                return "the argument references a column of the outer query, so the function is evaluated per outer row";
            case VariableReference variable when InterleavedExecutionGate.OptimizesForUnknown(model):
                return $"OPTIMIZE FOR UNKNOWN hides the value of {variable.Name} from interleaved execution";
            case VariableReference variable
                when !model.IgnoresStatementPins && StatementHints.OptimizesForVariable(model.EffectiveHints, variable.Name):
                return $"an OPTIMIZE FOR hint names {variable.Name}, so its value is not available to interleaved execution";
            case GlobalVariableExpression global when RuntimeGlobals.Contains(global.Name):
                return $"the argument reads {global.Name}, which has no compile-time value";
            case UnaryExpression unary:
                return BlockerOf(unary.Expression, model, catalog);
            case BinaryExpression binary:
                return BlockerOf(binary.FirstExpression, model, catalog) ?? BlockerOf(binary.SecondExpression, model, catalog);
            case CastCall cast:
                return BlockerOf(cast.Parameter, model, catalog);
            case TryCastCall tryCast:
                return BlockerOf(tryCast.Parameter, model, catalog);
            case ConvertCall convert:
                return BlockerOf(convert.Parameter, model, catalog) ?? BlockerOf(convert.Style, model, catalog);
            case TryConvertCall tryConvert:
                return BlockerOf(tryConvert.Parameter, model, catalog) ?? BlockerOf(tryConvert.Style, model, catalog);
            case FunctionCall call:
                return BlockerOfCall(call, model, catalog);
            default:
                return null;
        }
    }

    private static string? BlockerOfCall(FunctionCall call, StatementOptimizerModel model, DatabaseCatalog catalog)
    {
        if (call.CallTarget is MultiPartIdentifierCallTarget)
        {
            return BlockerOfUserFunction(call, model, catalog);
        }

        if (call.CallTarget is not null || ConditionalFunctions.Contains(call.FunctionName.Value))
        {
            return null;
        }

        if (call.Parameters.Count == 0 && OperandlessFunctions.Contains(call.FunctionName.Value))
        {
            return $"the argument calls {call.FunctionName.Value.ToUpperInvariant()}(), which has no operand to fold, so it is not evaluated before planning";
        }

        foreach (var parameter in call.Parameters)
        {
            if (BlockerOf(parameter, model, catalog) is { } blocker)
            {
                return blocker;
            }
        }

        return null;
    }

    private static string? BlockerOfUserFunction(FunctionCall call, StatementOptimizerModel model, DatabaseCatalog catalog)
    {
        var qualifiedName = catalog.ResolveSynonymName(SchemaObjectNameHelper.QualifyFunctionCall(call));
        if (!catalog.TryGetScalarUdfInfo(qualifiedName, out var info) || info is not { Kind: ScalarUdfKind.TSql })
        {
            return null;
        }

        var inliningSwitchedOff = catalog.IsScopedConfigurationDisabled("TSQL_SCALAR_UDF_INLINING")
            || model.PinHintActive("DISABLE_TSQL_SCALAR_UDF_INLINING");
        var (inlineability, _) = ScalarUdfInlineabilityClassifier.Classify(info, model.PreOptimizerLevel, inliningSwitchedOff);
        return inlineability == ScalarUdfInlineability.NotInlineable
            ? $"the argument calls the scalar UDF {qualifiedName}, which stays a function call that is not evaluated at compile time"
            : null;
    }
}
