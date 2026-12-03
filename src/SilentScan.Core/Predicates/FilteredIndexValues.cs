namespace SilentScan.Core.Predicates;

internal interface IFilterValue
{
    bool? SameAs(IFilterValue other);

    int? Order(IFilterValue other);
}

internal sealed record NumericFilterValue(decimal Value) : IFilterValue
{
    public bool? SameAs(IFilterValue other) => other is NumericFilterValue numeric ? Value == numeric.Value : null;

    public int? Order(IFilterValue other) => other is NumericFilterValue numeric ? Value.CompareTo(numeric.Value) : null;
}

internal sealed record TextFilterValue(string Key, bool Distinguishable, bool Orderable) : IFilterValue
{
    public bool? SameAs(IFilterValue other)
    {
        if (other is not TextFilterValue text)
        {
            return null;
        }

        if (string.Equals(Key, text.Key, StringComparison.Ordinal))
        {
            return true;
        }

        return Distinguishable && text.Distinguishable ? false : null;
    }

    public int? Order(IFilterValue other)
    {
        if (other is not TextFilterValue text)
        {
            return null;
        }

        if (string.Equals(Key, text.Key, StringComparison.Ordinal))
        {
            return 0;
        }

        return Orderable && text.Orderable ? Math.Sign(string.CompareOrdinal(Key, text.Key)) : null;
    }
}

internal sealed record RawFilterValue(string Text) : IFilterValue
{
    public bool? SameAs(IFilterValue other) =>
        other is RawFilterValue raw && string.Equals(Text, raw.Text, StringComparison.Ordinal) ? true : null;

    public int? Order(IFilterValue other) => SameAs(other) == true ? 0 : null;
}
