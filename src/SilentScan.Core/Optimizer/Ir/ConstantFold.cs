using SilentScan.Core.Rules;

namespace SilentScan.Core.Optimizer.Ir;

public readonly record struct FoldError(int Major, int Minor);

public readonly record struct CompiledFold(FoldError? Error, bool Evaluable);

public readonly record struct EvaluatedFold(FoldError? Error, int PendingIssueCount, object? Value);

public readonly record struct NativeTargetFacts(int OperatorClass, byte Flags318, byte Flags328);

public readonly record struct ExecutionLevelStatement(byte LevelFlags, int? FirstStatementType);

public sealed class UnhandledFoldErrorException : Exception
{
    public UnhandledFoldErrorException()
    {
    }

    public UnhandledFoldErrorException(string message)
        : base(message)
    {
    }

    public UnhandledFoldErrorException(string message, Exception innerException)
        : base(message, innerException)
    {
    }

    public UnhandledFoldErrorException(FoldError error)
        : base($"{error.Major}/{error.Minor}") => Error = error;

    public FoldError Error { get; }
}

public interface IConstantFoldEnvironment : IEngineErrorSink
{
    bool AllowsExternalEvaluation(BoundExpression expr);

    bool PrepareFold(BoundExpression expr);

    CompiledFold CompileFold(BoundExpression expr);

    bool EvaluatesWhenNotEvaluable(BoundExpression expr);

    EvaluatedFold EvaluateFold(BoundExpression expr, bool alternateLargeValueStore);

    BoundExpression GenerateConstant(object? value, TypeInfo type);

    void CompleteFold(BoundExpression expr, bool prepared);

    bool ExecutionLevelIsNativelyCompiled { get; }

    ExecutionLevelStatement ExecutionLevelStatement { get; }

    NativeTargetFacts NativeTargetOf(QueryBindState query);

    void ReportErrorWithMessages(int errorNumber, int firstMessage, int secondMessage);
}

public static class ConstantFold
{
    private const int PendingIssueMajor = 36;

    private const int PendingIssueMinor = 2;

    public const int NativeFoldError = 5337;

    public const int NativeExecutionFirstMessage = 0x8aa8;

    public const int NativeExecutionSecondMessage = 0x8aa9;

    public const int NativeTableFirstMessage = 0x8aa7;

    public const int NativeTableSecondMessage = 0x8a7a;

    private const byte TableLevelFlag = 0x02;

    private const int CreateTableStatement = 0xc6;

    private const int AlterTableStatement = 0xd8;

    private const int FirstNativeTargetClass = 0xff;

    private const int SecondNativeTargetClass = 0xfd;

    private const byte NativeTargetBit = 0x20;

    public static BoundExpression Fold(BoundOperator folding, BoundExpression expr, QueryBindState? query, IConstantFoldEnvironment environment, bool alternateLargeValueStore = false, bool evaluateAnyway = false)
    {
        ArgumentNullException.ThrowIfNull(folding);
        ArgumentNullException.ThrowIfNull(expr);
        ArgumentNullException.ThrowIfNull(environment);
        if (!IsFoldable(expr, environment) || folding.Type.Length == TypeInfo.UnlimitedLength || IsLargeObject(folding.Type))
        {
            return expr;
        }

        var prepared = environment.PrepareFold(expr);
        var compiled = environment.CompileFold(expr);
        if (compiled.Error is { } compileError)
        {
            return Abandon(compileError, expr, prepared, query, environment);
        }

        if (!compiled.Evaluable && !(evaluateAnyway && environment.EvaluatesWhenNotEvaluable(expr)))
        {
            environment.CompleteFold(expr, prepared);
            return expr;
        }

        var evaluated = environment.EvaluateFold(expr, alternateLargeValueStore);
        if (evaluated.Error is { } evaluateError)
        {
            return Abandon(evaluateError, expr, prepared, query, environment);
        }

        if (evaluated.PendingIssueCount != 0)
        {
            return Abandon(new FoldError(PendingIssueMajor, PendingIssueMinor), expr, prepared, query, environment);
        }

        var constant = environment.GenerateConstant(evaluated.Value, expr.Operator.Type);
        constant.Operator.Coercibility = expr.Operator.Coercibility;
        ((ConstantOperator)constant.Operator).ProducedByFold = true;
        environment.CompleteFold(expr, prepared);
        return constant;
    }

    public static bool IsFoldable(BoundExpression expr, IConstantFoldEnvironment environment)
    {
        ArgumentNullException.ThrowIfNull(expr);
        ArgumentNullException.ThrowIfNull(environment);
        foreach (var child in expr.Children)
        {
            if (child!.Operator.ClassNo != ScalarClassNo.Constant)
            {
                return false;
            }
        }

        return environment.AllowsExternalEvaluation(expr);
    }

    public static bool IsKnownFoldError(FoldError error)
    {
        var minor = error.Minor;
        return error.Major switch
        {
            2 or 22 or 23 => true,
            5 => minor is 6 or 17 or 18 or 35 or 36 or 37 or 42,
            26 => minor == 28,
            36 => minor is 2 or 23,
            62 => minor != 92,
            65 => minor is not (32 or 33 or 36 or 37),
            66 or 69 or 81 or 94 or 98 => true,
            103 => true,
            _ => false,
        };
    }

    private static bool IsLargeObject(TypeInfo type) =>
        ConversionTables.IsLargeObject(type.Ordinal ?? throw new ArgumentOutOfRangeException(nameof(type)));

    public static bool CreatesOrAltersTable(ExecutionLevelStatement level) =>
        (level.LevelFlags & TableLevelFlag) != 0 && level.FirstStatementType is CreateTableStatement or AlterTableStatement;

    public static bool TargetsNativeTable(NativeTargetFacts target) =>
        (target.OperatorClass == FirstNativeTargetClass && (target.Flags328 & NativeTargetBit) != 0)
        || (target.OperatorClass == SecondNativeTargetClass && (target.Flags318 & NativeTargetBit) != 0);

    private static BoundExpression Abandon(FoldError error, BoundExpression expr, bool prepared, QueryBindState? query, IConstantFoldEnvironment environment)
    {
        environment.CompleteFold(expr, prepared);
        if (!IsKnownFoldError(error))
        {
            throw new UnhandledFoldErrorException(error);
        }

        if (environment.ExecutionLevelIsNativelyCompiled)
        {
            environment.ReportErrorWithMessages(NativeFoldError, NativeExecutionFirstMessage, NativeExecutionSecondMessage);
        }

        if (CreatesOrAltersTable(environment.ExecutionLevelStatement) && query is not null && TargetsNativeTable(environment.NativeTargetOf(query)))
        {
            environment.ReportErrorWithMessages(NativeFoldError, NativeTableFirstMessage, NativeTableSecondMessage);
        }

        return expr;
    }
}
