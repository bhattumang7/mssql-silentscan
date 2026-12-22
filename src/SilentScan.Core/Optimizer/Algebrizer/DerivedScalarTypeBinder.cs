using SilentScan.Core.Optimizer.Ir;
using SilentScan.Core.Rules;
using SilentScan.Core.TypeInference;

namespace SilentScan.Core.Optimizer.Algebrizer;

public sealed record DerivedScalarType(SqlType? Type, string? Unsupported = null, bool Refused = false, int ErrorNumber = 0);

public static class DerivedScalarTypeBinder
{
    private const byte UntypedCode = 0x1f;

    private const byte NoCollationLabel = 3;

    private const int NoCollationForResultColumn = 451;

    public static DerivedScalarType Derive(ScalarOp expr, ColRefTable colRefs, BindSession session)
    {
        ArgumentNullException.ThrowIfNull(expr);
        ArgumentNullException.ThrowIfNull(colRefs);
        var derivation = new ScalarDerivation(session);
        var raisedBefore = derivation.Errors.Raised.Count;
        try
        {
            var builder = new BoundExpressionBuilder(colRefs, session, derivation);
            var root = builder.Build(expr);
            var derived = ScalarTreeTypeDerivation.Derive(root, derivation, false, true, out var result);
            var raised = derivation.Errors.Raised;
            derived = derived && raised.Count == raisedBefore && ChecksPass(builder.Clauses, derivation);
            if (derived && result.Operator.Coercibility == NoCollationLabel && TypeInfoConstruction.IsCharacterOrEncryptedCharacter(result.Operator.Type))
            {
                session.Report(new EngineError(NoCollationForResultColumn, 16, 1));
            }

            if (!derived || raised.Count > raisedBefore)
            {
                return new DerivedScalarType(null, Refused: true, ErrorNumber: raised.Count > raisedBefore ? raised[raisedBefore].Number : 0);
            }

            if (derivation.NotEvaluated is { } missingValue)
            {
                return new DerivedScalarType(null, missingValue);
            }

            var output = result.Operator.Type.Xvt == UntypedCode ? TypeInfoConstruction.Create(TdsTypeCode.SqlInt, true) : result.Operator.Type;
            return new DerivedScalarType(SqlTypeInfo.ToSqlType(output, CollationOf));
        }
        catch (NotSupportedException missing)
        {
            return new DerivedScalarType(null, missing.Message);
        }
    }

    private static bool ChecksPass(IReadOnlyList<ClauseExpression> clauses, ScalarDerivation derivation)
    {
        foreach (var clause in clauses)
        {
            var before = derivation.Errors.Raised.Count;
            if (!ScalarTreeTypeDerivation.Derive(clause.Expression, derivation, false, true, out var reduced) || derivation.Errors.Raised.Count > before)
            {
                return false;
            }

            if (clause.RefusesConstant)
            {
                derivation.ConsumeValue(reduced);
            }

            if (ClauseExpressionCheck.Check(clause with { Expression = reduced }) is { } refused)
            {
                derivation.Errors.Report(refused);
                return false;
            }
        }

        return true;
    }

    private static Collation? CollationOf(int word) =>
        CollationWords.TryGetName(word, out var name) && name is not null ? new Collation(name) : null;
}
