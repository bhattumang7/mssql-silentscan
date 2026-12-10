using System.Globalization;
using Microsoft.Data.SqlClient;
using SilentScan.Core.Catalog;

namespace SilentScan.Verify.Catalog;

public sealed record ColumnCorrelationProbeResult(
    long TotalRows,
    IReadOnlyDictionary<string, long> DistinctCountsByColumn,
    long JointDistinctCount,
    double IndependenceExpectedSelectivity,
    double EmpiricalJointSelectivity,
    double CorrelationRatio);

public sealed record JoinContainmentProbeResult(
    long LeftRows,
    long RightRows,
    long JoinRows,
    double EmpiricalSelectivity);

public sealed record AscendingKeyProbeResult(
    object? ActualMaxValue,
    object? HistogramMaxValue,
    bool ExceedsHistogramMax,
    long? RowsAboveHistogramMax);

public static class SampleDataStatisticsReader
{
    public const long DefaultMinimumSampleRows = 100;

    public static async Task<ColumnCorrelationProbeResult?> ProbeColumnCorrelationAsync(
        SqlConnection connection,
        CatalogTable table,
        IReadOnlyList<string> columnNames,
        long minimumSampleRows = DefaultMinimumSampleRows,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentNullException.ThrowIfNull(table);
        ArgumentNullException.ThrowIfNull(columnNames);

        if (columnNames.Count < 2)
        {
            throw new ArgumentException("At least two columns are required to probe column correlation.", nameof(columnNames));
        }

        if (table.RowCount is long cachedCount && cachedCount < minimumSampleRows)
        {
            return null;
        }

        var validatedColumns = ValidateColumns(table, columnNames);
        var tableRef = FormatTableReference(table);
        var sampleClause = FormatSampleClause(table);
        var readHint = FormatReadHint(table);
        var quotedColumns = string.Join(", ", validatedColumns.Select(QuoteIdentifier));
        var nonNullPredicate = string.Join(" AND ", validatedColumns.Select(c => $"{QuoteIdentifier(c)} IS NOT NULL"));

        var distinctExpressions = string.Join(
            ", ",
            validatedColumns.Select(c => $"COUNT_BIG(DISTINCT {QuoteIdentifier(c)})"));
        var summarySql = $"SELECT COUNT_BIG(*), SUM(CASE WHEN {nonNullPredicate} THEN CAST(1 AS BIGINT) ELSE CAST(0 AS BIGINT) END), {distinctExpressions} FROM {tableRef}{sampleClause} {readHint} OPTION (MAXDOP 1);";

        long totalRows;
        long nonNullRows;
        var distinctByColumn = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        await using (var command = connection.CreateReadOnlyCommand(summarySql))
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken))
        {
            if (!await reader.ReadAsync(cancellationToken))
            {
                return null;
            }

            totalRows = reader.GetInt64(0);
            if (totalRows < minimumSampleRows)
            {
                return null;
            }

            nonNullRows = await reader.IsDBNullAsync(1, cancellationToken) ? 0L : reader.GetInt64(1);
            for (var i = 0; i < validatedColumns.Count; i++)
            {
                distinctByColumn[validatedColumns[i]] = reader.GetInt64(i + 2);
            }
        }

        var jointSql = $"SELECT COUNT_BIG(*) FROM (SELECT DISTINCT {quotedColumns} FROM {tableRef}{sampleClause} {readHint} WHERE {nonNullPredicate}) AS d OPTION (MAXDOP 1);";

        long jointDistinctCount;
        await using (var jointCommand = connection.CreateReadOnlyCommand(jointSql))
        {
            var rawJoint = await jointCommand.ExecuteScalarAsync(cancellationToken);
            jointDistinctCount = Convert.ToInt64(rawJoint, CultureInfo.InvariantCulture);
        }

        var independenceSelectivity = 1.0;
        foreach (var col in validatedColumns)
        {
            var distinct = Math.Max(1L, distinctByColumn[col]);
            independenceSelectivity *= 1.0 / distinct;
        }

        var nonNullFraction = totalRows > 0 ? Math.Clamp((double)nonNullRows / totalRows, 0.0, 1.0) : 0.0;
        var empiricalJointSelectivity = jointDistinctCount > 0 ? nonNullFraction / jointDistinctCount : 0.0;
        var correlationRatio = independenceSelectivity > 0
            ? empiricalJointSelectivity / independenceSelectivity
            : 1.0;

        return new ColumnCorrelationProbeResult(
            TotalRows: totalRows,
            DistinctCountsByColumn: distinctByColumn,
            JointDistinctCount: jointDistinctCount,
            IndependenceExpectedSelectivity: independenceSelectivity,
            EmpiricalJointSelectivity: empiricalJointSelectivity,
            CorrelationRatio: correlationRatio);
    }

    public static async Task<JoinContainmentProbeResult?> ProbeJoinContainmentAsync(
        SqlConnection connection,
        CatalogTable leftTable,
        string leftKeyColumn,
        CatalogTable rightTable,
        string rightKeyColumn,
        long minimumSampleRows = DefaultMinimumSampleRows,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentNullException.ThrowIfNull(leftTable);
        ArgumentNullException.ThrowIfNull(rightTable);

        if ((leftTable.RowCount is long leftCached && leftCached < minimumSampleRows)
            || (rightTable.RowCount is long rightCached && rightCached < minimumSampleRows))
        {
            return null;
        }

        var leftCol = ValidateColumn(leftTable, leftKeyColumn);
        var rightCol = ValidateColumn(rightTable, rightKeyColumn);

        var leftRef = FormatTableReference(leftTable);
        var rightRef = FormatTableReference(rightTable);

        var leftSample = FormatSampleClause(leftTable);
        var rightSample = FormatSampleClause(rightTable);
        var leftHint = FormatReadHint(leftTable);
        var rightHint = FormatReadHint(rightTable);
        var leftRows = await ExecuteCountAsync(connection, $"SELECT COUNT_BIG(*) FROM {leftRef}{leftSample} {leftHint} OPTION (MAXDOP 1);", cancellationToken);
        var rightRows = await ExecuteCountAsync(connection, $"SELECT COUNT_BIG(*) FROM {rightRef}{rightSample} {rightHint} OPTION (MAXDOP 1);", cancellationToken);
        if (leftRows < minimumSampleRows || rightRows < minimumSampleRows)
        {
            return null;
        }

        var joinSql = $"SELECT COUNT_BIG(*) FROM {leftRef} AS l{leftSample} {leftHint} INNER JOIN {rightRef} AS r{rightSample} {rightHint} ON l.{QuoteIdentifier(leftCol)} = r.{QuoteIdentifier(rightCol)} OPTION (MAXDOP 1);";
        var joinRows = await ExecuteCountAsync(connection, joinSql, cancellationToken);

        var product = (double)leftRows * rightRows;
        var empiricalSelectivity = product > 0 ? joinRows / product : 0.0;

        return new JoinContainmentProbeResult(
            LeftRows: leftRows,
            RightRows: rightRows,
            JoinRows: joinRows,
            EmpiricalSelectivity: empiricalSelectivity);
    }

    public static async Task<AscendingKeyProbeResult> ProbeAscendingKeyAsync(
        SqlConnection connection,
        CatalogTable table,
        string columnName,
        CatalogStatisticsInfo? statistics = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentNullException.ThrowIfNull(table);

        var col = ValidateColumn(table, columnName);
        var stat = statistics ?? FindLeadingColumnStatistics(table, col);
        var histogramMax = stat?.HistogramSteps
            .Select(s => s.RangeHighKey)
            .LastOrDefault(k => k is not null);

        var tableRef = FormatTableReference(table);
        var readHint = FormatReadHint(table);
        var quotedCol = QuoteIdentifier(col);

        object? actualMax;
        await using (var maxCommand = connection.CreateReadOnlyCommand($"SELECT MAX({quotedCol}) FROM {tableRef} {readHint} OPTION (MAXDOP 1);"))
        {
            var raw = await maxCommand.ExecuteScalarAsync(cancellationToken);
            actualMax = raw is DBNull ? null : raw;
        }

        if (actualMax is null || histogramMax is null)
        {
            return new AscendingKeyProbeResult(
                ActualMaxValue: actualMax,
                HistogramMaxValue: histogramMax,
                ExceedsHistogramMax: false,
                RowsAboveHistogramMax: null);
        }

        var exceeds = CompareValues(actualMax, histogramMax) > 0;
        if (!exceeds)
        {
            return new AscendingKeyProbeResult(
                ActualMaxValue: actualMax,
                HistogramMaxValue: histogramMax,
                ExceedsHistogramMax: false,
                RowsAboveHistogramMax: 0);
        }

        await using var aboveCommand = connection.CreateReadOnlyCommand($"SELECT COUNT_BIG(*) FROM {tableRef} {readHint} WHERE {quotedCol} > @histMax OPTION (MAXDOP 1);");
        AddTypedParameter(aboveCommand, "@histMax", histogramMax, table.FindColumn(columnName)?.Type);
        var rawAbove = await aboveCommand.ExecuteScalarAsync(cancellationToken);
        var rowsAbove = Convert.ToInt64(rawAbove, CultureInfo.InvariantCulture);

        return new AscendingKeyProbeResult(
            ActualMaxValue: actualMax,
            HistogramMaxValue: histogramMax,
            ExceedsHistogramMax: true,
            RowsAboveHistogramMax: rowsAbove);
    }

    private static string FormatSampleClause(CatalogTable table) =>
        !table.IsMemoryOptimized && table.RowCount is > 100_000
            ? " TABLESAMPLE (100000 ROWS) REPEATABLE (42)"
            : string.Empty;

    private static string FormatReadHint(CatalogTable table) =>
        table.IsMemoryOptimized ? "WITH (SNAPSHOT)" : "WITH (NOLOCK)";

    private static CatalogStatisticsInfo? FindLeadingColumnStatistics(CatalogTable table, string columnName) =>
        table.EffectiveStatistics
            .Where(s => s.FilterDefinition is null
                && s.KeyColumns.Count > 0
                && string.Equals(s.KeyColumns[0], columnName, StringComparison.OrdinalIgnoreCase)
                && s.HistogramSteps.Count > 0)
            .OrderByDescending(s => s.Properties?.Rows ?? 0)
            .FirstOrDefault();

    private static async Task<long> ExecuteCountAsync(
        SqlConnection connection,
        string sql,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateReadOnlyCommand(sql);
        var raw = await command.ExecuteScalarAsync(cancellationToken);
        return Convert.ToInt64(raw, CultureInfo.InvariantCulture);
    }

    private static List<string> ValidateColumns(CatalogTable table, IReadOnlyList<string> columnNames)
    {
        var validated = new List<string>(columnNames.Count);
        foreach (var col in columnNames)
        {
            validated.Add(ValidateColumn(table, col));
        }

        return validated;
    }

    private static string ValidateColumn(CatalogTable table, string columnName)
    {
        var found = table.FindColumn(columnName)
            ?? throw new ArgumentException($"Column '{columnName}' was not found on table '{table.QualifiedName}'.", nameof(columnName));
        return found.Name;
    }

    private static string FormatTableReference(CatalogTable table) =>
        string.IsNullOrEmpty(table.SchemaName)
            ? QuoteIdentifier(table.Name)
            : $"{QuoteIdentifier(table.SchemaName)}.{QuoteIdentifier(table.Name)}";

    private static string QuoteIdentifier(string identifier) =>
        $"[{identifier.Replace("]", "]]", StringComparison.Ordinal)}]";

    private static void AddTypedParameter(SqlCommand command, string name, object value, SilentScan.Core.TypeInference.SqlType? columnType)
    {
        var dbType = columnType?.Category switch
        {
            SilentScan.Core.TypeInference.SqlTypeCategory.BigInt => System.Data.SqlDbType.BigInt,
            SilentScan.Core.TypeInference.SqlTypeCategory.Int => System.Data.SqlDbType.Int,
            SilentScan.Core.TypeInference.SqlTypeCategory.SmallInt => System.Data.SqlDbType.SmallInt,
            SilentScan.Core.TypeInference.SqlTypeCategory.TinyInt => System.Data.SqlDbType.TinyInt,
            SilentScan.Core.TypeInference.SqlTypeCategory.Bit => System.Data.SqlDbType.Bit,
            SilentScan.Core.TypeInference.SqlTypeCategory.Decimal => System.Data.SqlDbType.Decimal,
            SilentScan.Core.TypeInference.SqlTypeCategory.Money => System.Data.SqlDbType.Money,
            SilentScan.Core.TypeInference.SqlTypeCategory.SmallMoney => System.Data.SqlDbType.SmallMoney,
            SilentScan.Core.TypeInference.SqlTypeCategory.Float => System.Data.SqlDbType.Float,
            SilentScan.Core.TypeInference.SqlTypeCategory.Real => System.Data.SqlDbType.Real,
            SilentScan.Core.TypeInference.SqlTypeCategory.UniqueIdentifier => System.Data.SqlDbType.UniqueIdentifier,
            SilentScan.Core.TypeInference.SqlTypeCategory.Date => System.Data.SqlDbType.Date,
            SilentScan.Core.TypeInference.SqlTypeCategory.DateTime => System.Data.SqlDbType.DateTime,
            SilentScan.Core.TypeInference.SqlTypeCategory.SmallDateTime => System.Data.SqlDbType.SmallDateTime,
            SilentScan.Core.TypeInference.SqlTypeCategory.DateTime2 => System.Data.SqlDbType.DateTime2,
            SilentScan.Core.TypeInference.SqlTypeCategory.DateTimeOffset => System.Data.SqlDbType.DateTimeOffset,
            SilentScan.Core.TypeInference.SqlTypeCategory.Time => System.Data.SqlDbType.Time,
            SilentScan.Core.TypeInference.SqlTypeCategory.NVarChar => System.Data.SqlDbType.NVarChar,
            SilentScan.Core.TypeInference.SqlTypeCategory.NChar => System.Data.SqlDbType.NChar,
            SilentScan.Core.TypeInference.SqlTypeCategory.VarChar => System.Data.SqlDbType.VarChar,
            SilentScan.Core.TypeInference.SqlTypeCategory.Char => System.Data.SqlDbType.Char,
            SilentScan.Core.TypeInference.SqlTypeCategory.VarBinary => System.Data.SqlDbType.VarBinary,
            SilentScan.Core.TypeInference.SqlTypeCategory.Binary or SilentScan.Core.TypeInference.SqlTypeCategory.Timestamp => System.Data.SqlDbType.Binary,
            _ => (System.Data.SqlDbType?)null,
        };

        if (dbType is { } explicitType)
        {
            var param = command.Parameters.Add(name, explicitType);
            param.Value = value;
            return;
        }

        command.Parameters.AddWithValue(name, value);
    }

    private static int CompareValues(object left, object right)
    {
        if (left is byte[] leftBytes && right is byte[] rightBytes)
        {
            var minLen = Math.Min(leftBytes.Length, rightBytes.Length);
            for (var i = 0; i < minLen; i++)
            {
                var diff = leftBytes[i].CompareTo(rightBytes[i]);
                if (diff != 0)
                {
                    return diff;
                }
            }

            return leftBytes.Length.CompareTo(rightBytes.Length);
        }

        if (left.GetType() == right.GetType() && left is IComparable comparable)
        {
            return comparable.CompareTo(right);
        }

        if (IsNumeric(left) && IsNumeric(right))
        {
            try
            {
                return Convert.ToDecimal(left, CultureInfo.InvariantCulture)
                    .CompareTo(Convert.ToDecimal(right, CultureInfo.InvariantCulture));
            }
            catch (OverflowException)
            {
                return Convert.ToDouble(left, CultureInfo.InvariantCulture)
                    .CompareTo(Convert.ToDouble(right, CultureInfo.InvariantCulture));
            }
        }

        if (left is DateTime leftDt && right is DateTime rightDt)
        {
            return leftDt.CompareTo(rightDt);
        }

        if (left is DateTimeOffset leftDto && right is DateTimeOffset rightDto)
        {
            return leftDto.CompareTo(rightDto);
        }

        return string.Compare(
            Convert.ToString(left, CultureInfo.InvariantCulture),
            Convert.ToString(right, CultureInfo.InvariantCulture),
            StringComparison.Ordinal);
    }

    private static bool IsNumeric(object value) =>
        value is byte or sbyte or short or ushort or int or uint or long or ulong or float or double or decimal;
}
