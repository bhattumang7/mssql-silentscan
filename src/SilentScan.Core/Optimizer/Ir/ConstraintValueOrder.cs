using System.Data.SqlTypes;
using SilentScan.Core.Optimizer.Engine.Cardinality;
using SilentScan.Core.TypeInference;

namespace SilentScan.Core.Optimizer.Ir;

public sealed record OrderedConstant(string Text, SqlType Type);

internal static class ConstraintValueOrder
{
    [ThreadStatic]
    private static bool active;

    public static bool Active => active;

    public static IDisposable Enter()
    {
        var previous = active;
        active = true;
        return new Scope(previous);
    }

    public static bool IsModelled(SqlType type)
    {
        if (type.Category == SqlTypeCategory.UniqueIdentifier)
        {
            return true;
        }

        if (!type.IsStringFamily || type.Collation is null)
        {
            return false;
        }

        return type.IsUnicodeString
            ? EngineSqlSortOrder.WideBinarySortIdOf(type) is not null
                || (WindowsSortCompare.TryOptions(type.Collation.Name, out var options) && WindowsSortWeights.Source.Find(options.Version) is not null)
            : EngineSqlSortOrder.SortKeyIdOf(type.Collation) is { } sortId && EngineSqlSortOrder.IsModelledKeyOrder(sortId);
    }

    public static OrderedConstant? Order(SqlType type, string text)
    {
        if (!IsModelled(type))
        {
            return null;
        }

        var comparable = type.Category == SqlTypeCategory.UniqueIdentifier
            ? Guid.TryParse(text, out _)
            : type.IsUnicodeString || EngineSqlSortOrder.TryRawBytes(text, false, out _);
        return comparable ? new OrderedConstant(text, type) : null;
    }

    public static int Compare(SqlType type, string left, string right) =>
        type.Category == SqlTypeCategory.UniqueIdentifier
            ? new SqlGuid(Guid.Parse(left)).CompareTo(new SqlGuid(Guid.Parse(right)))
            : EngineSqlSortOrder.CompareStrings(type, left, right);

    private sealed class Scope(bool previous) : IDisposable
    {
        public void Dispose() => active = previous;
    }
}
