using Microsoft.SqlServer.TransactSql.ScriptDom;
using SilentScan.Core.TypeInference;

namespace SilentScan.Core.Predicates;

internal static class FractionalTargetType
{
    public static bool Holds(SqlType target) => target switch
    {
        { Category: SqlTypeCategory.Float or SqlTypeCategory.Real or SqlTypeCategory.Money or SqlTypeCategory.SmallMoney } => true,
        { Category: SqlTypeCategory.Decimal, Scale: > 0 } => true,
        _ => false,
    };

    public static bool Holds(DataTypeReference target) => target switch
    {
        SqlDataTypeReference { SqlDataTypeOption: SqlDataTypeOption.Float or SqlDataTypeOption.Real or SqlDataTypeOption.Money or SqlDataTypeOption.SmallMoney } => true,
        SqlDataTypeReference { SqlDataTypeOption: SqlDataTypeOption.Decimal or SqlDataTypeOption.Numeric, Parameters: [_, IntegerLiteral scale] } =>
            int.TryParse(scale.Value, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var digits) && digits > 0,
        _ => false,
    };
}
