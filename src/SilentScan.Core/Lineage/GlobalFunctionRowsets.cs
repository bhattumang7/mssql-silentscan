using Microsoft.SqlServer.TransactSql.ScriptDom;
using SilentScan.Core.TypeInference;

namespace SilentScan.Core.Lineage;

internal static class GlobalFunctionRowsets
{
    private const string ValueColumn = "value";

    public static List<ResolvedColumn> OpenJsonDefaultColumns() =>
    [
        new("key", new ColumnProvenance.Declared(new SqlType(SqlTypeCategory.NVarChar, Length: 4000))),
        new(ValueColumn, new ColumnProvenance.Declared(new SqlType(SqlTypeCategory.NVarChar, IsMax: true))),
        new("type", new ColumnProvenance.Declared(new SqlType(SqlTypeCategory.TinyInt))),
    ];

    public static ResolvedRelation? TryResolve(GlobalFunctionTableReference reference, Func<ScalarExpression, SqlType?> resolveArgument) =>
        TryResolveByName(reference.Name.Value, reference.Parameters, resolveArgument);

    public static ResolvedRelation ResolveAiGenerateChunks(SqlType? sourceType)
    {
        var chunkType = sourceType is { IsStringFamily: true } text ? SplitValue(text) : null;
        return new ResolvedRelation(
            QualifiedName: null,
            [
                new("chunk", ProvenanceOf(chunkType, "AI_GENERATE_CHUNKS source type")),
                new("chunk_order", new ColumnProvenance.Declared(new SqlType(SqlTypeCategory.BigInt))),
                new("chunk_offset", new ColumnProvenance.Declared(new SqlType(SqlTypeCategory.BigInt))),
                new("chunk_length", new ColumnProvenance.Declared(new SqlType(SqlTypeCategory.Int))),
            ]);
    }

    public static ResolvedRelation? TryResolveByName(string name, IList<ScalarExpression> parameters, Func<ScalarExpression, SqlType?> resolveArgument)
    {
        var firstArgument = parameters.Count > 0
            ? resolveArgument(parameters[0])
            : null;
        List<ResolvedColumn>? columns = null;
        if (string.Equals(name, "STRING_SPLIT", StringComparison.OrdinalIgnoreCase) && parameters.Count is 2 or 3)
        {
            var secondArgument = resolveArgument(parameters[1]);
            columns = [new(ValueColumn, ProvenanceOf(firstArgument is { IsStringFamily: true } text ? SplitValue(text, secondArgument) : null, "STRING_SPLIT input type"))];
            if (parameters.Count == 3 && parameters[2] is not NullLiteral && Common.IntegerLiterals.ValueOf(parameters[2]) is not 0)
            {
                columns.Add(new("ordinal", new ColumnProvenance.Declared(new SqlType(SqlTypeCategory.BigInt))));
            }
        }
        else if (string.Equals(name, "GENERATE_SERIES", StringComparison.OrdinalIgnoreCase) && parameters.Count is 2 or 3)
        {
            var stopType = resolveArgument(parameters[1]);
            var stepType = parameters.Count == 3 ? resolveArgument(parameters[2]) : null;
            var seriesType = ResolveGenerateSeriesType(firstArgument, stopType, stepType);
            columns = [new(ValueColumn, ProvenanceOf(seriesType, "GENERATE_SERIES start type"))];
        }
        else if (string.Equals(name, "REGEXP_MATCHES", StringComparison.OrdinalIgnoreCase) && parameters.Count is >= 2 and <= 5)
        {
            columns =
            [
                new("match_id", new ColumnProvenance.Declared(new SqlType(SqlTypeCategory.BigInt))),
                new("start_position", new ColumnProvenance.Declared(new SqlType(SqlTypeCategory.Int))),
                new("end_position", new ColumnProvenance.Declared(new SqlType(SqlTypeCategory.Int))),
                new("match_value", ProvenanceOf(firstArgument is { IsStringFamily: true } text ? text : null, "REGEXP_MATCHES input type")),
                new("substring_matches", new ColumnProvenance.Declared(new SqlType(SqlTypeCategory.Json))),
            ];
        }
        else if (string.Equals(name, "REGEXP_SPLIT_TO_TABLE", StringComparison.OrdinalIgnoreCase) && parameters.Count is >= 2 and <= 4)
        {
            columns =
            [
                new(ValueColumn, ProvenanceOf(firstArgument is { IsStringFamily: true } text ? text : null, "REGEXP_SPLIT_TO_TABLE input type")),
                new("ordinal", new ColumnProvenance.Declared(new SqlType(SqlTypeCategory.BigInt))),
            ];
        }
        else if (string.Equals(name, "UNPACK_INT", StringComparison.OrdinalIgnoreCase) && parameters.Count == 1)
        {
            columns = [new(ValueColumn, new ColumnProvenance.Declared(new SqlType(SqlTypeCategory.Int)))];
        }

        return columns is null ? null : new ResolvedRelation(QualifiedName: null, columns);
    }

    private static SqlType SplitValue(SqlType input, SqlType? separator = null)
    {
        var promoteToUnicode = separator?.Category is SqlTypeCategory.NChar or SqlTypeCategory.NVarChar or SqlTypeCategory.NText;
        var category = input.Category switch
        {
            SqlTypeCategory.Char => promoteToUnicode ? SqlTypeCategory.NVarChar : SqlTypeCategory.VarChar,
            SqlTypeCategory.VarChar => promoteToUnicode ? SqlTypeCategory.NVarChar : SqlTypeCategory.VarChar,
            SqlTypeCategory.NChar => SqlTypeCategory.NVarChar,
            var other => other,
        };
        return input with { Category = category };
    }

    private static ColumnProvenance ProvenanceOf(SqlType? type, string reason) =>
        type is null ? new ColumnProvenance.Unknown(reason) : new ColumnProvenance.Declared(type);

    private static SqlType? ResolveGenerateSeriesType(SqlType? start, SqlType? stop, SqlType? step)
    {
        SqlType?[] args = [start, stop, step];
        var nonNull = args.Where(a => a is not null).Cast<SqlType>().ToList();
        if (nonNull.Count == 0)
        {
            return null;
        }

        if (nonNull.Any(a => a.Category == SqlTypeCategory.Decimal))
        {
            var maxScale = 0;
            var maxIntDigits = 0;
            foreach (var arg in nonNull)
            {
                var (p, s) = arg.Category switch
                {
                    SqlTypeCategory.Decimal => (arg.Precision ?? 18, arg.Scale ?? 0),
                    SqlTypeCategory.TinyInt => (3, 0),
                    SqlTypeCategory.SmallInt => (5, 0),
                    SqlTypeCategory.Int => (10, 0),
                    SqlTypeCategory.BigInt => (19, 0),
                    _ => (0, -1),
                };
                if (s < 0)
                {
                    return null;
                }

                maxScale = Math.Max(maxScale, s);
                maxIntDigits = Math.Max(maxIntDigits, p - s);
            }

            var precision = maxIntDigits + maxScale;
            return precision <= 38 ? new SqlType(SqlTypeCategory.Decimal, Precision: precision, Scale: maxScale) : null;
        }

        var rank = nonNull.Max(a => a.Category switch
        {
            SqlTypeCategory.TinyInt => 1,
            SqlTypeCategory.SmallInt => 2,
            SqlTypeCategory.Int => 3,
            SqlTypeCategory.BigInt => 4,
            _ => 0,
        });
        return rank switch
        {
            1 => new SqlType(SqlTypeCategory.TinyInt),
            2 => new SqlType(SqlTypeCategory.SmallInt),
            3 => new SqlType(SqlTypeCategory.Int),
            4 => new SqlType(SqlTypeCategory.BigInt),
            _ => start ?? stop,
        };
    }
}
