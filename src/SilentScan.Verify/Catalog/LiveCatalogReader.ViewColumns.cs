using Microsoft.Data.SqlClient;
using SilentScan.Core.Catalog;
using SilentScan.Core.Diagnostics;

namespace SilentScan.Verify.Catalog;

public sealed partial class LiveCatalogReader
{
    private const int FilestreamOrdinal = 25;

    private static async Task<Dictionary<string, List<CatalogColumn>>> ReadViewStoredColumnsAsync(
        SqlConnection connection, CancellationToken cancellationToken)
    {
        const string sql = """
            SELECT c.object_id, s.name AS schema_name, t.name AS table_name, c.name AS column_name,
                   COALESCE(bt.name, ty.name) AS type_name, c.max_length, c.precision, c.scale, c.collation_name,
                   c.is_nullable, c.is_identity, c.is_computed, CONVERT(bit, NULL), c.is_ansi_padded,
                   CONVERT(nvarchar(40), NULL), CONVERT(nvarchar(40), NULL),
                   CONVERT(nvarchar(40), NULL), c.encryption_type,
                   c.is_masked, CONVERT(nvarchar(4000), NULL), c.generated_always_type, c.is_hidden,
                   CONVERT(bit, 0),
                   c.is_sparse, CONVERT(nvarchar(max), NULL),
                   c.is_filestream
            FROM sys.columns c
            JOIN sys.types ty ON ty.user_type_id = c.user_type_id
            LEFT JOIN sys.types bt ON bt.user_type_id = ty.system_type_id AND ty.is_user_defined = 1 AND ty.is_assembly_type = 0 AND ty.is_table_type = 0
            JOIN sys.views t ON t.object_id = c.object_id
            JOIN sys.schemas s ON s.schema_id = t.schema_id
            WHERE t.is_ms_shipped = 0
            ORDER BY c.object_id, c.column_id;
            """;

        await using var command = connection.CreateReadOnlyCommand(sql);
        var skipped = new SkipLedger();
        var columnsByView = new Dictionary<string, List<CatalogColumn>>(StringComparer.Ordinal);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            var qualifiedName = $"{reader.GetString(1)}.{reader.GetString(2)}";
            var filestream = reader.GetBoolean(FilestreamOrdinal);
            var (_, column) = await ReadColumnAsync(reader, skipped, cancellationToken);
            if (!columnsByView.TryGetValue(qualifiedName, out var columns))
            {
                columns = [];
                columnsByView[qualifiedName] = columns;
            }

            columns.Add(column with { IsFilestream = filestream });
        }

        return columnsByView;
    }
}
