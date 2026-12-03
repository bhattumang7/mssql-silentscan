namespace SilentScan.Core.Predicates;

internal sealed record ColumnSet(bool NullAllowed, ValueSet Values, bool UsesParameter = false)
{
    public static ColumnSet Everything { get; } = new(true, ValueSet.Full);

    public static ColumnSet NotNull { get; } = new(false, ValueSet.Full);

    public static ColumnSet NullOnly { get; } = new(true, ValueSet.Empty);

    public static ColumnSet ParameterValue { get; } = new(false, ValueSet.Full, UsesParameter: true);

    public bool IsContradiction => !NullAllowed && Values.IsEmpty;

    public ColumnSet? IntersectWith(ColumnSet other) =>
        Values.IntersectWith(other.Values) is { } values
            ? new ColumnSet(NullAllowed && other.NullAllowed, values, UsesParameter || other.UsesParameter)
            : null;

    public ColumnSet UnionWith(ColumnSet other) =>
        new(NullAllowed || other.NullAllowed, Values.UnionWith(other.Values), UsesParameter || other.UsesParameter);

    public bool? Implies(ColumnSet filter) =>
        NullAllowed && !filter.NullAllowed ? false : Values.IsSubsetOf(filter.Values);
}

internal enum ConjunctKind
{
    Nothing,

    Constraint,

    Multi,

    Opaque,
}

internal sealed record ConjunctConstraint(ConjunctKind Kind, string? Column = null, ColumnSet? Set = null)
{
    public static ConjunctConstraint Nothing { get; } = new(ConjunctKind.Nothing);

    public static ConjunctConstraint Multi { get; } = new(ConjunctKind.Multi);

    public static ConjunctConstraint Opaque { get; } = new(ConjunctKind.Opaque);

    public static ConjunctConstraint On(string column, ColumnSet set) => new(ConjunctKind.Constraint, column, set);
}
