using SilentScan.Core.TypeInference;

namespace SilentScan.Core.Predicates;

internal sealed record LengthTerm(int Length, IReadOnlyList<string> Variables)
{
    public static LengthTerm Of(int length) => new(length, []);

    public static LengthTerm OfVariable(string name) => new(0, [name]);

    public static LengthTerm OfType(SqlType? type) => Of(type is { IsStringFamily: true } ? CapacityOf(type) : 0);

    public static int CapacityOf(SqlType type) => type.IsMax || type.IsLegacyLob || type.Category == SqlTypeCategory.Json ? int.MaxValue : type.Length ?? 0;

    public static int Sum(int first, int second) => (int)Math.Min((long)first + second, int.MaxValue);

    public LengthTerm Then(LengthTerm other) => new(Sum(Length, other.Length), [.. Variables, .. other.Variables]);
}

internal sealed class VariableValueLengths
{
    private readonly Dictionary<string, List<LengthTerm>> _sources = new(StringComparer.OrdinalIgnoreCase);

    private readonly HashSet<string> _usedAsNumbers = new(StringComparer.OrdinalIgnoreCase);

    private readonly Dictionary<string, SqlType?> _declaredTypes = new(StringComparer.OrdinalIgnoreCase);

    public void Declare(string variable, SqlType? type) => _declaredTypes[variable] = type;

    public void Record(string variable, IEnumerable<LengthTerm> terms)
    {
        if (!_sources.TryGetValue(variable, out var recorded))
        {
            _sources[variable] = recorded = [];
        }

        recorded.AddRange(terms);
    }

    public void RecordNumericUse(string variable) => _usedAsNumbers.Add(variable);

    public bool CanExceed(string variable, int limit) =>
        !_usedAsNumbers.Contains(variable) && LongestValue(variable, []) > limit;

    private int LongestValue(string variable, HashSet<string> visiting)
    {
        var capacity = _declaredTypes.GetValueOrDefault(variable) is { } type ? LengthTerm.CapacityOf(type) : int.MaxValue;
        if (!visiting.Add(variable))
        {
            return capacity;
        }

        var longest = 0;
        foreach (var term in _sources.GetValueOrDefault(variable) ?? [])
        {
            var length = term.Variables.Aggregate(
                term.Length, (sum, source) => LengthTerm.Sum(sum, LongestValue(source, visiting)));
            longest = Math.Max(longest, length);
        }

        visiting.Remove(variable);
        return Math.Min(longest, capacity);
    }
}
