using Microsoft.Data.SqlClient;
using SilentScan.Core.Predicates;
using SilentScan.Core.Rules;

namespace SilentScan.Verify.Oracle;

public sealed class OrderByCollationTertiaryKeyVerifier : RuleVerifier<OrderByCollationTertiaryKeyFinding>
{
    public override string RuleId => FindingRuleIds.OrderByCollationTertiaryKeyRuleId;

    protected override Perturbation Describe(OrderByCollationTertiaryKeyFinding finding)
    {
        if (TableAddress.TryParse(finding.TableQualifiedName) is not { } table || ColumnAddress.TryParse(finding.TableQualifiedName, finding.ColumnName) is not { } column)
        {
            return Perturbation.NotApplicable("The finding does not name a plain table and column the probe can address.");
        }

        return new Perturbation(
            [table.Touched],
            Difference.PlanChanged,
            static (_, _, _) => Task.FromResult(0),
            (connection, transaction, cancellationToken) => TertiaryCollationProbe.RelaxAsync(connection, transaction, finding.TableQualifiedName, finding.ColumnName, cancellationToken),
            static _ => false,
            options: new PerturbationOptions(Claim: PlanClaims.TertiaryOrderSortLost(finding.ColumnName)));
    }
}

[VerifierSupport]
internal static class TertiaryCollationProbe
{
    private const string UnflaggedCollation = "SQL_Latin1_General_CP1_CI_AS";

    private const string ColumnShape = """
        SELECT TYPE_NAME(c.user_type_id), c.max_length, c.is_nullable
        FROM sys.columns AS c
        WHERE c.object_id = OBJECT_ID(@table) AND c.name = @column;
        """;

    private const string DependentIndexes = """
        SELECT i.index_id, i.name, i.is_unique, i.type, i.has_filter, i.is_primary_key, i.is_unique_constraint
        FROM sys.indexes AS i
        WHERE i.object_id = OBJECT_ID(@table) AND i.index_id > 0
            AND EXISTS (SELECT 1 FROM sys.index_columns AS ic JOIN sys.columns AS c ON c.object_id = ic.object_id AND c.column_id = ic.column_id
                WHERE ic.object_id = i.object_id AND ic.index_id = i.index_id AND c.name = @column);
        """;

    private const string IndexColumns = """
        SELECT c.name, ic.is_descending_key, ic.is_included_column
        FROM sys.index_columns AS ic JOIN sys.columns AS c ON c.object_id = ic.object_id AND c.column_id = ic.column_id
        WHERE ic.object_id = OBJECT_ID(@table) AND ic.index_id = @index
        ORDER BY ic.is_included_column, ic.key_ordinal, ic.index_column_id;
        """;

    public static async Task<int> RelaxAsync(
        SqlConnection connection, SqlTransaction transaction, string table, string column, CancellationToken cancellationToken)
    {
        string? shape = null;
        await using (var read = new SqlCommand(ColumnShape, connection, transaction))
        {
            read.Parameters.AddWithValue("@table", table);
            read.Parameters.AddWithValue("@column", column);
            await using var reader = await read.ExecuteReaderAsync(cancellationToken);
            if (await reader.ReadAsync(cancellationToken))
            {
                shape = $"{reader.GetString(0)}({reader.GetInt16(1)}) COLLATE {UnflaggedCollation} {(reader.GetBoolean(2) ? "NULL" : "NOT NULL")}";
            }
        }

        if (shape is null)
        {
            return 0;
        }

        var drops = new List<string>();
        var creates = new List<string>();
        var indexes = new List<(int Id, string Name, bool Unique, int Type, bool Filtered, bool Constraint)>();
        await using (var read = new SqlCommand(DependentIndexes, connection, transaction))
        {
            read.Parameters.AddWithValue("@table", table);
            read.Parameters.AddWithValue("@column", column);
            await using var reader = await read.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                indexes.Add((reader.GetInt32(0), reader.GetString(1), reader.GetBoolean(2), reader.GetByte(3), reader.GetBoolean(4), reader.GetBoolean(5) || reader.GetBoolean(6)));
            }
        }

        foreach (var index in indexes)
        {
            if (index.Filtered || index.Constraint || index.Type != 2)
            {
                return 0;
            }

            var keys = new List<string>();
            var included = new List<string>();
            await using var read = new SqlCommand(IndexColumns, connection, transaction);
            read.Parameters.AddWithValue("@table", table);
            read.Parameters.AddWithValue("@index", index.Id);
            await using var reader = await read.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                var name = "[" + reader.GetString(0).Replace("]", "]]", StringComparison.Ordinal) + "]";
                if (reader.GetBoolean(2))
                {
                    included.Add(name);
                }
                else
                {
                    keys.Add(name + (reader.GetBoolean(1) ? " DESC" : " ASC"));
                }
            }

            var indexName = "[" + index.Name.Replace("]", "]]", StringComparison.Ordinal) + "]";
            drops.Add($"DROP INDEX {indexName} ON {table};");
            creates.Add($"CREATE {(index.Unique ? "UNIQUE " : string.Empty)}NONCLUSTERED INDEX {indexName} ON {table} ({string.Join(", ", keys)}){(included.Count > 0 ? $" INCLUDE ({string.Join(", ", included)})" : string.Empty)};");
        }

        var script = string.Concat(drops) + $"ALTER TABLE {table} ALTER COLUMN [{column.Replace("]", "]]", StringComparison.Ordinal)}] {shape};" + string.Concat(creates);
        await using var run = new SqlCommand(script, connection, transaction);
        await run.ExecuteNonQueryAsync(cancellationToken);
        return 1;
    }
}
