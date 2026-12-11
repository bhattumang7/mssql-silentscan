using System.Globalization;
using Microsoft.Data.SqlClient;
using SilentScan.Bench.Scenarios;
using SilentScan.Core.Common;

namespace SilentScan.Bench.Execution;

public static class SyntheticTableSeeder
{
    public static async Task SeedAsync(SqlConnection connection, TypePairScenario scenario, string tableName, int rowCount, CancellationToken cancellationToken = default)
    {

        if (!SqlIdentifier.IsValidSimpleIdentifier(tableName))
        {
            throw new ArgumentException($"'{tableName}' is not a safe SQL identifier for a synthetic table name.", nameof(tableName));
        }

        await using (var createCommand = connection.CreateCommand())
        {
            createCommand.CommandText = $"""
                DROP TABLE IF EXISTS dbo.{tableName};
                CREATE TABLE dbo.{tableName}
                (
                    Id   INT              NOT NULL PRIMARY KEY,
                    Code {scenario.ColumnTypeDdl} NOT NULL
                );
                """;
            createCommand.CommandTimeout = 60;
            await createCommand.ExecuteNonQueryAsync(cancellationToken);
        }

        await using (var seedCommand = connection.CreateCommand())
        {
            seedCommand.CommandText = $"""
                ;WITH Tally AS
                (
                    SELECT TOP ({rowCount.ToString(CultureInfo.InvariantCulture)}) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS n
                    FROM sys.all_columns a CROSS JOIN sys.all_columns b
                )
                INSERT INTO dbo.{tableName} (Id, Code)
                SELECT n, {scenario.SeedValueExpression} FROM Tally;
                """;
            seedCommand.CommandTimeout = 300;
            await seedCommand.ExecuteNonQueryAsync(cancellationToken);
        }

        await using var indexCommand = connection.CreateCommand();
        indexCommand.CommandText = $"CREATE INDEX IX_{tableName}_Code ON dbo.{tableName}(Code);";
        indexCommand.CommandTimeout = 300;
        await indexCommand.ExecuteNonQueryAsync(cancellationToken);
    }
}
