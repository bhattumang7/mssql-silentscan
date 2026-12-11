using SilentScan.Core.Rules;
using SilentScan.Core.TypeInference;

namespace SilentScan.Core.Predicates;

internal static class KeyOperandTypeRules
{
    public static bool KeepsColumnUnconverted(SqlType? column, SqlType? operand)
    {
        if (column is null || operand is null)
        {
            return false;
        }

        var comparisonCollation = column.IsStringFamily && operand.IsStringFamily
            ? ExpressionTypeInferencer.DominantCollation(column.Collation, operand.Collation)
            : null;
        if (ConversionModel.Compare(column, operand, comparisonCollation) is { } outcome)
        {
            return !outcome.ImplicitConversionFails
                && !outcome.ColumnConverted
                && outcome.Decision is { KeepsSeek: true };
        }

        return OperandConversion.Compare(column.Category, operand.Category) is > 0;
    }
}
