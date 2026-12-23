using SilentScan.Core.TypeInference;

namespace SilentScan.Core.Optimizer.Costing;

public readonly record struct RecordColumn(int MaxBytes, bool IsVariable, bool IsBit)
{
    public static RecordColumn? From(SqlType? type)
    {
        if (type is null || type.IsMax)
        {
            return null;
        }

        if (type.Category == SqlTypeCategory.Bit)
        {
            return new RecordColumn(1, false, true);
        }

        if (!HashKeyTypes.TryMaxLengthBytes(type, out var bytes))
        {
            return null;
        }

        var variable = type.Category is SqlTypeCategory.VarChar or SqlTypeCategory.NVarChar or SqlTypeCategory.VarBinary;
        return new RecordColumn(bytes, variable, false);
    }

    public static RecordColumn? FromHashed(SqlType? type)
    {
        if (type is not null && type.IsMax && type.Category is SqlTypeCategory.VarChar or SqlTypeCategory.NVarChar or SqlTypeCategory.VarBinary)
        {
            return new RecordColumn(LargeObjectHashedBytes, true, false);
        }

        var column = From(type);
        if (column is { IsVariable: true } variable)
        {
            return new RecordColumn(variable.MaxBytes + HashedLengthPrefixBytes, false, false);
        }

        return column;
    }

    private const int LargeObjectHashedBytes = 96;
    private const int HashedLengthPrefixBytes = 2;
}

public readonly record struct HashRecordSize(uint FixedPart, long MaxBytes)
{
    public double Width => (FixedPart + (uint)MaxBytes) >> 1;

    public double AverageBytes => (FixedPart + (double)(uint)MaxBytes) / 2.0;
}

public readonly record struct HashAggregateRecord(double Width, double KeyBytes);

public static class HashRecordWidth
{
    private const int HashFixedColumnBytes = 4;
    private const int HashColumnCount = 3;
    private const int RecordHeaderBytes = 4;
    private const int MinimumRecordBytes = 9;

    public static double Compute(IReadOnlyList<RecordColumn> columns) => Measure(columns).Width;

    public static HashAggregateRecord ForAggregate(IReadOnlyList<RecordColumn> hashedColumns, IReadOnlyList<RecordColumn> childColumns)
    {
        var keyRecord = Measure(hashedColumns);
        var fullRecord = Measure([.. hashedColumns, .. childColumns]);
        return new HashAggregateRecord(fullRecord.Width, keyRecord.MaxBytes);
    }

    public static HashRecordSize Measure(IReadOnlyList<RecordColumn> columns) => Measure(columns, HashColumnCount);

    public static HashRecordSize MeasureKeys(IReadOnlyList<RecordColumn> columns) => Measure(columns, 0);

    public static long? TemporaryRecordBytes(IReadOnlyList<RecordColumn> columns)
    {
        foreach (var column in columns)
        {
            if (column.IsVariable)
            {
                return null;
            }
        }

        return Measure(columns, 0).MaxBytes;
    }

    private static HashRecordSize Measure(IReadOnlyList<RecordColumn> columns, int hashColumnCount)
    {
        long fixedBytes = RecordHeaderBytes;
        long variableMaxBytes = 0;
        long variableCount = 0;
        long columnCount = 0;
        var bitCounter = 7;

        foreach (var column in columns)
        {
            columnCount++;
            if (column.IsBit)
            {
                bitCounter = (bitCounter + 1) & 7;
                if (bitCounter == 0)
                {
                    fixedBytes++;
                }
            }
            else if (column.IsVariable)
            {
                variableCount++;
                variableMaxBytes += column.MaxBytes;
            }
            else
            {
                fixedBytes += column.MaxBytes;
            }
        }

        fixedBytes += hashColumnCount * HashFixedColumnBytes;
        columnCount += hashColumnCount;

        var maxBytes = fixedBytes;
        if (columnCount != 0)
        {
            maxBytes += 2 + ((columnCount + 7) >> 3);
        }

        if (variableCount != 0)
        {
            maxBytes += 2 + variableMaxBytes + (variableCount * 2);
        }

        if (maxBytes < MinimumRecordBytes)
        {
            maxBytes = MinimumRecordBytes;
        }

        return new HashRecordSize((uint)Math.Min(fixedBytes, 0xffff), maxBytes);
    }
}
