using System.Globalization;
using Microsoft.Data.SqlClient;
using SilentScan.Core.Rules;
using SilentScan.Core.TypeInference;
using SilentScan.Tests.Predicates;

namespace SilentScan.Tests.Rules;

public sealed class TypeComparabilityFixture : ScannedDatabaseFixture
{
    protected override string Script => """
        CREATE TABLE dbo.ComparabilityProbe
        (
            Id INT NOT NULL PRIMARY KEY,
            H HIERARCHYID NULL
        );
        GO
        """;
}

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.VerdictScanForcedRuleId)]
public sealed class TypeComparabilityOracleTests(TypeComparabilityFixture fixture) : IClassFixture<TypeComparabilityFixture>
{
    [Theory]
    [InlineData("XML", SqlTypeCategory.Xml)]
    [InlineData("TEXT", SqlTypeCategory.Text)]
    [InlineData("NTEXT", SqlTypeCategory.NText)]
    [InlineData("IMAGE", SqlTypeCategory.Image)]
    [InlineData("JSON", SqlTypeCategory.Json)]
    [InlineData("GEOMETRY", SqlTypeCategory.Geometry)]
    [InlineData("GEOGRAPHY", SqlTypeCategory.Geography)]
    public async Task NonComparableSameTypeEquality_FailsInSqlServerAndInConversionModel(string sqlTypeSyntax, SqlTypeCategory category)
    {
        var type = new SqlType(category);
        var outcome = ConversionModel.Compare(type, type, comparisonCollation: null);
        Assert.NotNull(outcome);
        Assert.True(outcome.Value.ImplicitConversionFails);

        var control = new SqlType(SqlTypeCategory.HierarchyId);
        var controlOutcome = ConversionModel.Compare(control, control, comparisonCollation: null);
        Assert.NotNull(controlOutcome);
        Assert.False(controlOutcome.Value.ImplicitConversionFails);

        foreach (var server in fixture.Servers)
        {
            await using var connection = server.Connect();
            await connection.OpenAsync();

            if (category == SqlTypeCategory.Json)
            {
                await using var verCmd = new SqlCommand("SELECT CAST(SERVERPROPERTY('ProductMajorVersion') AS INT);", connection);
                if (Convert.ToInt32(await verCmd.ExecuteScalarAsync(), CultureInfo.InvariantCulture) < 17)
                {
                    continue;
                }
            }

            var sql = category is SqlTypeCategory.Text or SqlTypeCategory.NText or SqlTypeCategory.Image
                ? $"SELECT CASE WHEN CAST(NULL AS {sqlTypeSyntax}) = CAST(NULL AS {sqlTypeSyntax}) THEN 1 ELSE 0 END;"
                : $"DECLARE @a {sqlTypeSyntax}, @b {sqlTypeSyntax}; SELECT CASE WHEN @a = @b THEN 1 ELSE 0 END;";
            await using var cmd = new SqlCommand(sql, connection);
            await Assert.ThrowsAsync<SqlException>(() => cmd.ExecuteScalarAsync());

            await using var controlCmd = new SqlCommand("DECLARE @h1 HIERARCHYID = '/', @h2 HIERARCHYID = '/'; SELECT CASE WHEN @h1 = @h2 THEN 1 ELSE 0 END;", connection);
            var controlResult = await controlCmd.ExecuteScalarAsync();
            Assert.Equal(1, Convert.ToInt32(controlResult, CultureInfo.InvariantCulture));
        }
    }
}
