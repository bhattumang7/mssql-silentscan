using System.Globalization;
using Microsoft.Data.SqlClient;
using SilentScan.Core.Rules;
using SilentScan.Core.TypeInference;
using SilentScan.Tests.Predicates;

namespace SilentScan.Tests.Rules;

public sealed class SqlVariantOperandClashFixture : ScannedDatabaseFixture
{
    protected override string Script => """
        CREATE TABLE dbo.VariantClashProbe
        (
            Id INT NOT NULL PRIMARY KEY,
            V SQL_VARIANT NULL,
            Vc VARCHAR(20) NULL
        );
        GO
        CREATE PROCEDURE dbo.ProbeVariantClash
        AS
        BEGIN
            SET NOCOUNT ON;
            SELECT Id FROM dbo.VariantClashProbe WHERE V = Vc;
        END
        GO
        """;
}

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.VerdictScanForcedRuleId)]
public sealed class SqlVariantOperandClashOracleTests(SqlVariantOperandClashFixture fixture) : IClassFixture<SqlVariantOperandClashFixture>
{
    [Theory]
    [InlineData("VARCHAR(MAX)", SqlTypeCategory.VarChar, true)]
    [InlineData("NVARCHAR(MAX)", SqlTypeCategory.NVarChar, true)]
    [InlineData("VARBINARY(MAX)", SqlTypeCategory.VarBinary, true)]
    [InlineData("TIMESTAMP", SqlTypeCategory.Timestamp, false)]
    public async Task SqlVariantComparedWithLobOrTimestamp_RejectsWithOperandTypeClashOnSqlServerAndInVerdictClassifier(
        string sqlTypeSyntax, SqlTypeCategory category, bool isMax)
    {
        var variant = new SqlType(SqlTypeCategory.SqlVariant);
        var other = new SqlType(category, IsMax: isMax);

        Assert.Equal(Verdict.OperandClash, VerdictClassifier.Classify(variant, other));
        Assert.Equal(Verdict.OperandClash, VerdictClassifier.Classify(other, variant));

        var control = new SqlType(SqlTypeCategory.VarChar, Length: 20);
        Assert.Equal(Verdict.SeekPreserved, VerdictClassifier.Classify(variant, control));

        foreach (var server in fixture.Servers)
        {
            await using var connection = server.Connect();
            await connection.OpenAsync();

            var sql = $"DECLARE @v SQL_VARIANT = 1, @o {sqlTypeSyntax}; SELECT CASE WHEN @v = @o THEN 1 ELSE 0 END;";
            await using var cmd = new SqlCommand(sql, connection);
            var ex = await Assert.ThrowsAsync<SqlException>(() => cmd.ExecuteScalarAsync());
            Assert.Equal(206, ex.Number);

            await using var controlCmd = new SqlCommand("DECLARE @v SQL_VARIANT = 1, @c VARCHAR(20) = 'a'; SELECT CASE WHEN @v = @c THEN 1 ELSE 0 END;", connection);
            var controlResult = await controlCmd.ExecuteScalarAsync();
            Assert.Equal(0, Convert.ToInt32(controlResult, CultureInfo.InvariantCulture));
        }
    }
}
