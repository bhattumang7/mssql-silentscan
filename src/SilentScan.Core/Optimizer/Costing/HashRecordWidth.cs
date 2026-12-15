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
}

public static class HashRecordWidth
{
    private const int HashFixedColumnBytes = 4;
    private const int HashColumnCount = 3;
    private const int RecordHeaderBytes = 4;
    private const int MinimumRecordBytes = 9;

    public static double Compute(IReadOnlyList<RecordColumn> columns)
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

        fixedBytes += HashColumnCount * HashFixedColumnBytes;
        columnCount += HashColumnCount;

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

        var fixedPart = (uint)Math.Min(fixedBytes, 0xffff);
        return (fixedPart + (uint)maxBytes) >> 1;
    }
}
