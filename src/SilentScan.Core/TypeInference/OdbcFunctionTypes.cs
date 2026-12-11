using Microsoft.SqlServer.TransactSql.ScriptDom;

namespace SilentScan.Core.TypeInference;

public static class OdbcFunctionTypes
{
    private static readonly Dictionary<string, SqlType> Fixed = new Dictionary<string, SqlType>(StringComparer.OrdinalIgnoreCase)
    {
        ["CURDATE"] = new(SqlTypeCategory.VarChar, Length: 10),
        ["CURRENT_DATE"] = new(SqlTypeCategory.VarChar, Length: 10),
        ["CURTIME"] = new(SqlTypeCategory.VarChar, Length: 30),
        ["CURRENT_TIME"] = new(SqlTypeCategory.VarChar, Length: 30),
        ["CURRENT_TIMESTAMP"] = new(SqlTypeCategory.VarChar, Length: 30),
        ["NOW"] = new(SqlTypeCategory.DateTime),
        ["TIMESTAMPADD"] = new(SqlTypeCategory.DateTime),
        ["DAYNAME"] = new(SqlTypeCategory.NVarChar, Length: 30),
        ["MONTHNAME"] = new(SqlTypeCategory.NVarChar, Length: 30),
        ["USER"] = new(SqlTypeCategory.NVarChar, Length: 128),
        ["DATABASE"] = new(SqlTypeCategory.NVarChar, Length: 128),
        ["DAYOFMONTH"] = new(SqlTypeCategory.Int),
        ["DAYOFWEEK"] = new(SqlTypeCategory.Int),
        ["DAYOFYEAR"] = new(SqlTypeCategory.Int),
        ["HOUR"] = new(SqlTypeCategory.Int),
        ["MINUTE"] = new(SqlTypeCategory.Int),
        ["MONTH"] = new(SqlTypeCategory.Int),
        ["QUARTER"] = new(SqlTypeCategory.Int),
        ["SECOND"] = new(SqlTypeCategory.Int),
        ["WEEK"] = new(SqlTypeCategory.Int),
        ["YEAR"] = new(SqlTypeCategory.Int),
        ["TIMESTAMPDIFF"] = new(SqlTypeCategory.Int),
        ["LENGTH"] = new(SqlTypeCategory.Int),
        ["OCTET_LENGTH"] = new(SqlTypeCategory.Int),
        ["BIT_LENGTH"] = new(SqlTypeCategory.Int),
        ["LOCATE"] = new(SqlTypeCategory.Int),
        ["ASCII"] = new(SqlTypeCategory.Int),
        ["DIFFERENCE"] = new(SqlTypeCategory.Int),
        ["SQRT"] = new(SqlTypeCategory.Float),
        ["PI"] = new(SqlTypeCategory.Float),
        ["RAND"] = new(SqlTypeCategory.Float),
        ["LOG"] = new(SqlTypeCategory.Float),
        ["EXP"] = new(SqlTypeCategory.Float),
        ["SIN"] = new(SqlTypeCategory.Float),
        ["COS"] = new(SqlTypeCategory.Float),
        ["TAN"] = new(SqlTypeCategory.Float),
        ["COT"] = new(SqlTypeCategory.Float),
        ["ASIN"] = new(SqlTypeCategory.Float),
        ["ACOS"] = new(SqlTypeCategory.Float),
        ["ATAN"] = new(SqlTypeCategory.Float),
        ["ATAN2"] = new(SqlTypeCategory.Float),
        ["ROWCOUNT_BIG"] = new(SqlTypeCategory.BigInt),
        ["GEOGRAPHYSTDISTANCE"] = new(SqlTypeCategory.Float),
        ["GEOMETRYSTDISTANCE"] = new(SqlTypeCategory.Float),
        ["GEOMETRYSTBOUNDARY"] = new(SqlTypeCategory.Geometry),
        ["GEOMETRYMAKEVALID"] = new(SqlTypeCategory.Geometry),
        ["GEOGRAPHYMAKEVALID"] = new(SqlTypeCategory.Geography),
        ["GEOGRAPHYSTCONTAINS"] = new(SqlTypeCategory.Bit),
        ["GEOMETRYSTCONTAINS"] = new(SqlTypeCategory.Bit),
        ["GEOGRAPHYSTINTERSECTS"] = new(SqlTypeCategory.Bit),
        ["GEOMETRYSTINTERSECTS"] = new(SqlTypeCategory.Bit),
        ["GEOGRAPHYSTWITHIN"] = new(SqlTypeCategory.Bit),
        ["GEOMETRYSTWITHIN"] = new(SqlTypeCategory.Bit),
    };

    private static readonly HashSet<string> ValueOfFirstArgument = new(StringComparer.OrdinalIgnoreCase)
    {
        "IFNULL",
    };

    private static readonly Dictionary<string, string> BuiltinEquivalents = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
    {
        ["LEFT"] = "LEFT",
        ["RIGHT"] = "RIGHT",
        ["SUBSTRING"] = "SUBSTRING",
        ["REPLACE"] = "REPLACE",
        ["CONCAT"] = "CONCAT",
        ["SPACE"] = "SPACE",
        ["CHAR"] = "CHAR",
        ["SOUNDEX"] = "SOUNDEX",
        ["REPEAT"] = "REPLICATE",
        ["UCASE"] = "UPPER",
        ["LCASE"] = "LOWER",
        ["LTRIM"] = "LTRIM",
        ["RTRIM"] = "RTRIM",
        ["ABS"] = "ABS",
        ["CEILING"] = "CEILING",
        ["FLOOR"] = "FLOOR",
        ["LOG10"] = "LOG10",
        ["POWER"] = "POWER",
        ["ROUND"] = "ROUND",
        ["SIGN"] = "SIGN",
        ["DEGREES"] = "DEGREES",
        ["RADIANS"] = "RADIANS",
    };

    private static readonly Dictionary<string, SqlType> OdbcConvertTypes = new Dictionary<string, SqlType>(StringComparer.OrdinalIgnoreCase)
    {
        ["SQL_CHAR"] = new(SqlTypeCategory.Char, Length: 8000),
        ["SQL_VARCHAR"] = new(SqlTypeCategory.VarChar, Length: 8000),
        ["SQL_LONGVARCHAR"] = new(SqlTypeCategory.VarChar, IsMax: true),
        ["SQL_WCHAR"] = new(SqlTypeCategory.NChar, Length: 4000),
        ["SQL_WVARCHAR"] = new(SqlTypeCategory.NVarChar, Length: 4000),
        ["SQL_WLONGVARCHAR"] = new(SqlTypeCategory.NVarChar, IsMax: true),
        ["SQL_BINARY"] = new(SqlTypeCategory.Binary, Length: 8000),
        ["SQL_VARBINARY"] = new(SqlTypeCategory.VarBinary, Length: 8000),
        ["SQL_LONGVARBINARY"] = new(SqlTypeCategory.VarBinary, IsMax: true),
        ["SQL_BIT"] = new(SqlTypeCategory.Bit),
        ["SQL_TINYINT"] = new(SqlTypeCategory.TinyInt),
        ["SQL_SMALLINT"] = new(SqlTypeCategory.SmallInt),
        ["SQL_INTEGER"] = new(SqlTypeCategory.Int),
        ["SQL_BIGINT"] = new(SqlTypeCategory.BigInt),
        ["SQL_REAL"] = new(SqlTypeCategory.Real),
        ["SQL_FLOAT"] = new(SqlTypeCategory.Float),
        ["SQL_DOUBLE"] = new(SqlTypeCategory.Float),
        ["SQL_DECIMAL"] = new(SqlTypeCategory.Decimal, Precision: 18, Scale: 0),
        ["SQL_NUMERIC"] = new(SqlTypeCategory.Decimal, Precision: 18, Scale: 0),
        ["SQL_DATE"] = new(SqlTypeCategory.DateTime),
        ["SQL_TIME"] = new(SqlTypeCategory.DateTime),
        ["SQL_TIMESTAMP"] = new(SqlTypeCategory.DateTime),
        ["SQL_TYPE_DATE"] = new(SqlTypeCategory.Date),
        ["SQL_TYPE_TIME"] = new(SqlTypeCategory.Time, Scale: 7),
        ["SQL_TYPE_TIMESTAMP"] = new(SqlTypeCategory.DateTime),
        ["SQL_GUID"] = new(SqlTypeCategory.UniqueIdentifier),
    };

    public static SqlType? Resolve(OdbcFunctionCall call, Func<ScalarExpression, SqlType?> resolveArgument, Func<string, IList<ScalarExpression>, SqlType?> resolveBuiltin)
    {
        var name = call.Name?.Value;
        if (name is null)
        {
            return null;
        }

        if (string.Equals(name, "MOD", StringComparison.OrdinalIgnoreCase) && call.Parameters.Count == 2)
        {
            return resolveArgument(new BinaryExpression
            {
                BinaryExpressionType = BinaryExpressionType.Modulo,
                FirstExpression = call.Parameters[0],
                SecondExpression = call.Parameters[1],
            });
        }

        if (string.Equals(name, "CONVERT", StringComparison.OrdinalIgnoreCase)
            && call.Parameters is [_, OdbcConvertSpecification { Identifier.Value: { } sqlTypeName }])
        {
            return OdbcConvertTypes.GetValueOrDefault(sqlTypeName);
        }

        if (Fixed.TryGetValue(name, out var fixedType))
        {
            return fixedType;
        }

        if (ValueOfFirstArgument.Contains(name))
        {
            return call.Parameters.Count > 0 ? resolveArgument(call.Parameters[0]) : null;
        }

        return BuiltinEquivalents.TryGetValue(name, out var builtin) ? resolveBuiltin(builtin, call.Parameters) : null;
    }
}
