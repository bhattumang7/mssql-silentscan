using SilentScan.Core.Optimizer.Ir;
using SilentScan.Core.Rules;
using SilentScan.Core.TypeInference;

namespace SilentScan.Core.Optimizer.Algebrizer;

public sealed record DerivedScalarType(SqlType? Type, string? Unsupported = null, bool Refused = false, int ErrorNumber = 0);

public static class DerivedScalarTypeBinder
{
    private const byte UntypedCode = 0x1f;

    public static DerivedScalarType Derive(ScalarOp expr, ColRefTable colRefs, BindSession session)
    {
        ArgumentNullException.ThrowIfNull(expr);
        ArgumentNullException.ThrowIfNull(colRefs);
        var derivation = new ScalarDerivation(session);
        var raisedBefore = derivation.Errors.Raised.Count;
        try
        {
            var root = new BoundExpressionBuilder(colRefs, session, derivation).Build(expr);
            var derived = ScalarTreeTypeDerivation.Derive(root, derivation, false, true);
            var raised = derivation.Errors.Raised;
            if (!derived || raised.Count > raisedBefore)
            {
                return new DerivedScalarType(null, Refused: true, ErrorNumber: raised.Count > raisedBefore ? raised[raisedBefore].Number : 0);
            }

            var output = root.Operator.Type.Xvt == UntypedCode ? TypeInfoConstruction.Create(TdsTypeCode.SqlInt, true) : root.Operator.Type;
            return new DerivedScalarType(SqlTypeInfo.ToSqlType(output, CollationOf));
        }
        catch (NotSupportedException missing)
        {
            return new DerivedScalarType(null, missing.Message);
        }
    }

    private static Collation? CollationOf(int word) =>
        CollationWords.TryGetName(word, out var name) && name is not null ? new Collation(name) : null;
}
