using System.Globalization;
using System.Xml.Linq;
using Microsoft.Data.SqlClient;
using SilentScan.Core.Optimizer.Costing;
using SilentScan.Core.TypeInference;

namespace SilentScan.Tests.Integration;

internal static class ShowplanCostOracle
{
    public static readonly XNamespace Ns = "http://schemas.microsoft.com/sqlserver/2004/07/showplan";

    public static XElement Unwrap(XElement relOp)
    {
        var current = relOp;
        while ((string?)current.Attribute("PhysicalOp") == "Filter")
        {
            current = current.Elements().First(e => e.Name == Ns + "Filter").Elements(Ns + "RelOp").First();
        }

        return current;
    }

    public static async Task<List<RecordColumn>> OutputRecordColumnsAsync(string connectionString, XElement relOp)
    {
        var result = new List<RecordColumn>();
        foreach (var reference in relOp.Element(Ns + "OutputList")!.Elements(Ns + "ColumnReference"))
        {
            var table = (string)reference.Attribute("Table")!;
            var column = (string)reference.Attribute("Column")!;
            var types = await KeyColumnsAsync(connectionString, table.Trim('[', ']'), [column]);
            var recordColumn = RecordColumn.From(types[0].Type);
            Assert.NotNull(recordColumn);
            result.Add(recordColumn.Value);
        }

        return result;
    }

    public static string TableOf(XElement relOp) =>
        relOp.Descendants(Ns + "Object").First().Attribute("Table")!.Value.Trim('[', ']');

    public static double D(XElement e, string attribute) =>
        double.Parse((string)e.Attribute(attribute)!, CultureInfo.InvariantCulture);

    public static void AssertClose(string label, double actual, double expected)
    {
        var allowed = Math.Max(1e-6, expected * 1e-4);
        Assert.True(
            Math.Abs(actual - expected) <= allowed,
            $"{label}: SilentScan={actual:F7}, SQLServer={expected:F7}");
    }

    public static async Task<bool> HighEndMachineAsync(string connectionString)
    {
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync();
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT CAST(value_in_use AS bigint) FROM sys.configurations WHERE name = N'max server memory (MB)'";
        var megabytes = Convert.ToDouble(await cmd.ExecuteScalarAsync(), CultureInfo.InvariantCulture);
        return megabytes * 1024.0 * 1024.0 > 4294967296.0;
    }

    public static async Task<List<HashKeyColumn>> KeyColumnsAsync(string connectionString, string table, IReadOnlyList<string> columns)
    {
        var result = new List<HashKeyColumn>();
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync();
        foreach (var column in columns)
        {
            await using var cmd = connection.CreateCommand();
            cmd.CommandText = "SELECT t.name, c.max_length, c.precision, c.scale, c.is_nullable FROM sys.columns c JOIN sys.types t ON t.user_type_id = c.user_type_id WHERE c.object_id = OBJECT_ID(@t) AND c.name = @c";
            cmd.Parameters.AddWithValue("@t", $"dbo.{table}");
            cmd.Parameters.AddWithValue("@c", column);
            await using var reader = await cmd.ExecuteReaderAsync();
            Assert.True(await reader.ReadAsync());
            var name = reader.GetString(0);
            var maxLength = (int)reader.GetInt16(1);
            var precision = (int)reader.GetByte(2);
            var scale = (int)reader.GetByte(3);
            var nullable = reader.GetBoolean(4);
            result.Add(new HashKeyColumn(TypeOf(name, maxLength, precision, scale), nullable));
        }

        return result;
    }

    public static SqlType TypeOf(string name, int maxLength, int precision, int scale) => name switch
    {
        "int" => new SqlType(SqlTypeCategory.Int),
        "bigint" => new SqlType(SqlTypeCategory.BigInt),
        "smallint" => new SqlType(SqlTypeCategory.SmallInt),
        "tinyint" => new SqlType(SqlTypeCategory.TinyInt),
        "bit" => new SqlType(SqlTypeCategory.Bit),
        "char" => new SqlType(SqlTypeCategory.Char, maxLength),
        "varchar" => new SqlType(SqlTypeCategory.VarChar, maxLength),
        "nvarchar" => new SqlType(SqlTypeCategory.NVarChar, maxLength / 2),
        "date" => new SqlType(SqlTypeCategory.Date),
        "datetime" => new SqlType(SqlTypeCategory.DateTime),
        "smalldatetime" => new SqlType(SqlTypeCategory.SmallDateTime),
        "decimal" => new SqlType(SqlTypeCategory.Decimal, Precision: precision, Scale: scale),
        "binary" => new SqlType(SqlTypeCategory.Binary, maxLength),
        "uniqueidentifier" => new SqlType(SqlTypeCategory.UniqueIdentifier),
        "real" => new SqlType(SqlTypeCategory.Real),
        "float" => new SqlType(SqlTypeCategory.Float),
        _ => throw new InvalidOperationException(name),
    };

    public static async Task ExecuteAsync(string connectionString, string sql)
    {
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync();
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = sql;
        await cmd.ExecuteNonQueryAsync();
    }

    public static async Task<XDocument> GetPlanAsync(string connectionString, string sql)
    {
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync();
        await using (var on = connection.CreateCommand())
        {
            on.CommandText = "SET SHOWPLAN_XML ON;";
            await on.ExecuteNonQueryAsync();
        }

        try
        {
            await using var cmd = connection.CreateCommand();
            cmd.CommandText = sql;
            return XDocument.Parse((string)(await cmd.ExecuteScalarAsync())!);
        }
        finally
        {
            await using var off = connection.CreateCommand();
            off.CommandText = "SET SHOWPLAN_XML OFF;";
            await off.ExecuteNonQueryAsync();
        }
    }
}
