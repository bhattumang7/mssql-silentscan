using Microsoft.SqlServer.TransactSql.ScriptDom;
using SilentScan.Core.TypeInference;

namespace SilentScan.Core.Lineage;

internal static class GlobalFunctionRowsets
{
    public static List<ResolvedColumn> OpenJsonDefaultColumns() =>
    [
        new("key", new ColumnProvenance.Declared(new SqlType(SqlTypeCategory.NVarChar, Length: 4000))),
        new("value", new ColumnProvenance.Declared(new SqlType(SqlTypeCategory.NVarChar, IsMax: true))),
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
            columns = [new("value", ProvenanceOf(firstArgument is { IsStringFamily: true } text ? SplitValue(text, secondArgument) : null, "STRING_SPLIT input type"))];
            if (parameters.Count == 3 && parameters[2] is not NullLiteral && Common.IntegerLiterals.ValueOf(parameters[2]) is not 0)
            {
                columns.Add(new("ordinal", new ColumnProvenance.Declared(new SqlType(SqlTypeCategory.BigInt))));
            }
        }
        else if (string.Equals(name, "GENERATE_SERIES", StringComparison.OrdinalIgnoreCase) && parameters.Count is 2 or 3)
        {
            var seriesType = firstArgument ?? resolveArgument(parameters[1]);
            columns = [new("value", ProvenanceOf(seriesType, "GENERATE_SERIES start type"))];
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
                new("value", ProvenanceOf(firstArgument is { IsStringFamily: true } text ? text : null, "REGEXP_SPLIT_TO_TABLE input type")),
                new("ordinal", new ColumnProvenance.Declared(new SqlType(SqlTypeCategory.BigInt))),
            ];
        }
        else if (string.Equals(name, "UNPACK_INT", StringComparison.OrdinalIgnoreCase) && parameters.Count == 1)
        {
            columns = [new("value", new ColumnProvenance.Declared(new SqlType(SqlTypeCategory.Int)))];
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
}
