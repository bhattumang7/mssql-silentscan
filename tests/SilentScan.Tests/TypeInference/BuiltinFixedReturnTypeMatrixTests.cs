using Microsoft.Data.SqlClient;
using SilentScan.Verify;
using Microsoft.SqlServer.TransactSql.ScriptDom;
using SilentScan.Core.Parsing;
using SilentScan.Core.Rules;
using SilentScan.Core.TypeInference;

namespace SilentScan.Tests.TypeInference;

public sealed class BuiltinFixedReturnTypeMatrixTests
{
    private static readonly string[] NotProbed = ["NEWSEQUENTIALID"];

    private static readonly string[] CheckedByStoredTypeOracle = ["JSON_CONTAINS", "VECTOR_DISTANCE", "VECTOR_NORM", "VECTORPROPERTY"];

    private static readonly string[] NeedsAPreviewFeatureOrExternalModel =
    [
        "AI_ANALYZE_SENTIMENT", "AI_CLASSIFY", "AI_EXTRACT", "AI_FIX_GRAMMAR", "AI_GENERATE_EMBEDDINGS", "AI_GENERATE_RESPONSE",
        "AI_SUMMARIZE", "AI_TRANSLATE", "INVOKE_EXTERNAL_API", "JSON_MERGE_PATCH",
    ];

    public static TheoryData<string> UnavailableFunctions() => [.. NeedsAPreviewFeatureOrExternalModel];

    [Theory]
    [MemberData(nameof(UnavailableFunctions))]
    public async Task UnprobedFunction_StaysUnavailableOnTheLatestTestServer(string function)
    {
        Assert.Contains(function, BuiltinFunctionTypeResolver.FixedReturnTypeFunctionNames, StringComparer.OrdinalIgnoreCase);

        await using var connection = new SqlConnection(SqlServerOptions.LocalDockerLatest.BuildConnectionString(database: null));
        await connection.OpenAsync();
        await using var command = new SqlCommand("SELECT COUNT(*) FROM sys.all_objects WHERE name = @name;", connection);
        command.Parameters.AddWithValue("@name", function);
        Assert.Equal(0, (int)(await command.ExecuteScalarAsync())!);
        command.CommandText = function == "AI_GENERATE_EMBEDDINGS"
            ? "SELECT AI_GENERATE_EMBEDDINGS(N'x' USE MODEL NoSuchModel);"
            : $"SELECT {function}(N'x', N'x');";
        await Assert.ThrowsAsync<SqlException>(() => command.ExecuteScalarAsync());
    }

    private static SqlType FromEngineText(string systemTypeName)
    {
        var parser = new TSql160Parser(initialQuotedIdentifiers: true);
        var fragment = parser.Parse(new StringReader($"DECLARE @x {systemTypeName};"), out var errors);
        Assert.Empty(errors);
        var declare = (DeclareVariableStatement)((TSqlScript)fragment).Batches[0].Statements[0];
        return SqlTypeReferenceResolver.Resolve(declare.Declarations[0].DataType, columnCollation: null)!;
    }

    public static TheoryData<string> FixedReturnFunctions() =>
        [.. BuiltinFunctionTypeResolver.FixedReturnTypeFunctionNames.Where(n => !NotProbed.Contains(n, StringComparer.OrdinalIgnoreCase) && !CheckedByStoredTypeOracle.Contains(n, StringComparer.OrdinalIgnoreCase) && !NeedsAPreviewFeatureOrExternalModel.Contains(n, StringComparer.OrdinalIgnoreCase)).OrderBy(n => n)];

    [Theory]
    [MemberData(nameof(FixedReturnFunctions))]
    public void FixedReturnType_MatchesWhatTheEngineReportsForEveryProbedShape(string function)
    {
        var ours = BuiltinFunctionTypeResolver.ResolveFixedReturnType(function)!;
        var cells = BuiltinMatrix.Instance.ForFunction(function).Concat(BuiltinMatrix.Latest.ForFunction(function)).Where(c => !c.ResultType.StartsWith(BuiltinMatrix.ErrorPrefix, StringComparison.Ordinal)).ToList();

        Assert.NotEmpty(cells);
        foreach (var cell in cells)
        {
            var engine = FromEngineText(cell.ResultType);
            Assert.Equal(engine.Category, ours.Category);
            if (ours is { LengthKnown: true, Length: not null })
            {
                Assert.Equal(engine.Length, ours.Length);
            }

            if (ours.Scale is not null)
            {
                Assert.Equal(engine.Scale, ours.Scale);
            }
        }
    }
}
