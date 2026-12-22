using SilentScan.Core.Optimizer.Ir;
using SilentScan.Core.TypeInference;

namespace SilentScan.Core.Optimizer.Algebrizer;

public sealed record DerivedScalarType(SqlType? Type, string? Unsupported = null, bool Refused = false, int ErrorNumber = 0);

public static class DerivedScalarTypeBinder
{
    public static DerivedScalarType Derive(ScalarOp expr, ColRefTable colRefs, BindSession session)
    {
        ArgumentNullException.ThrowIfNull(expr);
        ArgumentNullException.ThrowIfNull(colRefs);
        var derivation = new ScalarDerivation(session);
        var raisedBefore = derivation.Errors.Raised.Count;
        try
        {
            var root = new BoundExpressionBuilder(colRefs, session, derivation).Build(expr);
            if (!ScalarTreeTypeDerivation.Derive(root, derivation, false, true))
            {
                var raised = derivation.Errors.Raised;
                return new DerivedScalarType(null, Refused: true, ErrorNumber: raised.Count > raisedBefore ? raised[^1].Number : 0);
            }

            return new DerivedScalarType(SqlTypeInfo.ToSqlType(root.Operator.Type, CollationOf));
        }
        catch (NotSupportedException missing)
        {
            return new DerivedScalarType(null, missing.Message);
        }
    }

    private static Collation? CollationOf(int word) =>
        CollationWords.TryGetName(word, out var name) && name is not null ? new Collation(name) : null;
}
