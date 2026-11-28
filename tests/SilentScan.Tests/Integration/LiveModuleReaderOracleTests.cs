using Microsoft.Data.SqlClient;
using SilentScan.Tests.Support;
using SilentScan.Verify.Catalog;

namespace SilentScan.Tests.Integration;

[Trait("Category", "Oracle")]
public sealed class LiveModuleReaderOracleTests : OracleTestFixture
{
    protected override string Ddl => """
        CREATE TABLE dbo.Orders (OrderId INT NOT NULL);
        GO
        CREATE VIEW dbo.vOrders AS SELECT OrderId FROM dbo.Orders;
        GO
        CREATE PROCEDURE dbo.usp_Find AS SELECT OrderId FROM dbo.vOrders;
        GO
        CREATE FUNCTION dbo.fn_One() RETURNS TABLE AS RETURN SELECT 1 AS One;
        GO
        CREATE PROCEDURE dbo.usp_Secret WITH ENCRYPTION AS SELECT 1;
        GO
        CREATE RULE dbo.rPositive AS @v > 0;
        """;

    [Fact]
    public async Task ReadAsync_SplitsReadableEncryptedAndNonStandardModules()
    {
        var result = await new LiveModuleReader(Options.BuildConnectionString(DatabaseName)).ReadAsync();

        Assert.Equal(
            ["dbo.fn_One:IF", "dbo.usp_Find:P", "dbo.vOrders:V"],
            result.Modules.Select(m => $"{m.QualifiedName}:{m.ObjectTypeCode}").Order(StringComparer.Ordinal));
        Assert.Contains("SELECT OrderId FROM dbo.vOrders", Assert.Single(result.Modules, m => m.ObjectName == "usp_Find").Definition, StringComparison.Ordinal);
        Assert.Equal(
            ["dbo.rPositive:NonStandardModuleType", "dbo.usp_Secret:Encrypted"],
            result.Unanalyzable.Select(u => $"{u.QualifiedName}:{u.Reason}").Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task ReadAsync_ForALoginThatCannotSeeDefinitions_ReportsTheVisibleModulesAsEncrypted()
    {
        var login = $"SilentScanModuleReader_{Guid.NewGuid():N}";
        const string Password = "Reader!Pass2026x";
        await ExecuteAsync($"""
            EXEC (N'CREATE LOGIN [{login}] WITH PASSWORD = N''{Password}'', CHECK_POLICY = OFF');
            CREATE USER [{login}] FOR LOGIN [{login}];
            GRANT EXECUTE ON dbo.usp_Find TO [{login}];
            GRANT SELECT ON dbo.vOrders TO [{login}];
            """);
        try
        {
            var connectionString = new SqlConnectionStringBuilder(Options.BuildConnectionString(DatabaseName)) { UserID = login, Password = Password }.ConnectionString;

            var result = await new LiveModuleReader(connectionString).ReadAsync();

            Assert.Empty(result.Modules);
            Assert.Equal(
                ["dbo.rPositive:NonStandardModuleType", "dbo.usp_Find:Encrypted", "dbo.vOrders:Encrypted"],
                result.Unanalyzable.Select(u => $"{u.QualifiedName}:{u.Reason}").Order(StringComparer.Ordinal));
        }
        finally
        {
            SqlConnection.ClearAllPools();
            await ExecuteAsync($"DROP USER [{login}];");
            await using var master = new SqlConnection(Options.BuildConnectionString());
            await master.OpenAsync();
            await using var drop = new SqlCommand($"DROP LOGIN [{login}];", master);
            await drop.ExecuteNonQueryAsync();
        }
    }
}
