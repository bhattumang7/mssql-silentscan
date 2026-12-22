using System.Globalization;

namespace SilentScan.Core.Optimizer.Ir;

public sealed class DeclaredNameComparer : IEqualityComparer<string>
{
    private const CompareOptions Loose =
        CompareOptions.IgnoreCase | CompareOptions.IgnoreNonSpace | CompareOptions.IgnoreKanaType | CompareOptions.IgnoreWidth;

    private static readonly CompareInfo Invariant = CultureInfo.InvariantCulture.CompareInfo;

    public static DeclaredNameComparer Instance { get; } = new();

    public bool Equals(string? x, string? y)
    {
        if (string.Equals(x, y, StringComparison.Ordinal))
        {
            return true;
        }

        return Invariant.Compare(x, y, Loose) == 0
            ? throw new NotSupportedException($"Whether the names {x} and {y} are the same depends on the server collation.")
            : false;
    }

    public int GetHashCode(string obj)
    {
        ArgumentNullException.ThrowIfNull(obj);
        return Invariant.GetHashCode(obj, Loose);
    }
}
