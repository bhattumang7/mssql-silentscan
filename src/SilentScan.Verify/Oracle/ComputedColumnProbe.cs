using System.Text.RegularExpressions;

namespace SilentScan.Verify.Oracle;

[VerifierSupport]
internal static partial class ComputedColumnProbe
{
    [GeneratedRegex(@"^[A-Za-z_][A-Za-z0-9_]*$")]
    private static partial Regex PlainIdentifier();

    public static Perturbation Describe(string? tableQualifiedName, string columnName, string? expression)
    {
        if (TableAddress.TryParse(tableQualifiedName) is not { } table
            || string.IsNullOrEmpty(expression)
            || !PlainIdentifier().IsMatch(columnName))
        {
            return Perturbation.NotApplicable("The finding does not name a plain table, column and wrapping expression the probe can address.");
        }

        return new Perturbation(
            [table.Touched],
            Difference.PlanChanged,
            static (_, _, _) => Task.FromResult(0),
            async (connection, transaction, cancellationToken) =>
            {
                await TableAddress.ExecuteAsync(connection, transaction, "SET ARITHABORT ON;", cancellationToken);
                await TableAddress.ExecuteAsync(
                    connection, transaction, $"ALTER TABLE {table.Table} ADD silentscan_probe_column AS ({expression});", cancellationToken);
                var created = await TableAddress.ExecuteAsync(
                    connection, transaction, $"CREATE INDEX silentscan_probe_index ON {table.Table} (silentscan_probe_column);", cancellationToken);
                await TableAddress.ExecuteAsync(connection, transaction, IndexUnindexedComputedColumns(table.Table), cancellationToken);
                return created;
            },
            static _ => false,
            options: new PerturbationOptions(
                TouchesReadAfterCondition: true,
                Claim: PlanClaims.SeekGainedThroughProbeIndex(table.Touched.Name, columnName)));
    }

    private static string IndexUnindexedComputedColumns(string table) =>
        $"""
        DECLARE @table NVARCHAR(300) = N'{table.Replace("'", "''", StringComparison.Ordinal)}';
        DECLARE @column_id INT, @name SYSNAME, @statement NVARCHAR(MAX);
        DECLARE probe_columns CURSOR LOCAL FAST_FORWARD FOR
            SELECT c.column_id, c.name FROM sys.computed_columns AS c
            WHERE c.object_id = OBJECT_ID(@table) AND c.name <> N'silentscan_probe_column'
              AND NOT EXISTS (
                  SELECT 1 FROM sys.index_columns AS ic
                  JOIN sys.indexes AS i ON i.object_id = ic.object_id AND i.index_id = ic.index_id
                  WHERE ic.object_id = c.object_id AND ic.column_id = c.column_id AND ic.key_ordinal = 1 AND i.is_disabled = 0);
        OPEN probe_columns;
        FETCH NEXT FROM probe_columns INTO @column_id, @name;
        WHILE @@FETCH_STATUS = 0
        BEGIN
            SET @statement = N'CREATE INDEX silentscan_probe_cc_' + CAST(@column_id AS NVARCHAR(10)) + N' ON ' + @table + N' (' + QUOTENAME(@name) + N');';
            BEGIN TRY
                EXEC(@statement);
            END TRY
            BEGIN CATCH
                SET @column_id = @column_id;
            END CATCH;
            FETCH NEXT FROM probe_columns INTO @column_id, @name;
        END;
        CLOSE probe_columns;
        DEALLOCATE probe_columns;
        """;
}
