using SilentScan.Core.TypeInference;

namespace SilentScan.Core.Optimizer.Ir;

public sealed partial class ConstraintProperty
{
    public ConstraintProperty AndNotNullable(ColRefId colRef) => Constrain(colRef, ConstraintDomain.NotNull);

    public ConstraintProperty KeepOnly(ColRefSet cols) => Filter(cols.Contains);

    public ConstraintProperty Remove(ColRefSet cols) => Filter(column => !cols.Contains(column));

    public ConstraintProperty BlowUpForViewRepresentation()
    {
        var next = new Dictionary<ColRefId, ConstraintDomain>(_domains);
        foreach (var (column, domain) in _domains)
        {
            if (!domain.AllowsNull && !domain.HasIntervalObject)
            {
                next[column] = domain.WithIntervalObject();
            }
        }

        return new ConstraintProperty(next, _comparisons, _notNullColumns, _constantColumns, IsContradiction);
    }

    public bool IsConstant(ColRefId colRef, ColRefEquivalenceClasses? equivalences = null)
    {
        if (IsContradiction)
        {
            return false;
        }

        var members = (equivalences ?? ColRefEquivalenceClasses.Empty).GetClass(colRef).ToList();
        if (members.Any(_constantColumns.Contains))
        {
            return true;
        }

        var domain = ClassDomain(members);
        if (domain.Intervals.Count == 0)
        {
            return domain.AllowsNull;
        }

        if (!domain.AllowsNull && domain.Intervals is [var only] && IsSingleValued(only))
        {
            return true;
        }

        return members.Any(m => _comparisons.TryGetValue(m, out var comparisons) && comparisons.Any(c => IsEqualityMask(c.Mask)));
    }

    private ConstraintProperty Filter(Func<ColRefId, bool> keeps)
    {
        if (IsContradiction)
        {
            return this;
        }

        var next = new Dictionary<ColRefId, ConstraintDomain>();
        foreach (var (column, domain) in _domains)
        {
            if (keeps(column))
            {
                next[column] = domain;
            }
        }

        var keptComparisons = new Dictionary<ColRefId, IReadOnlyList<ConstComparison>>();
        foreach (var (column, comparisons) in _comparisons)
        {
            if (keeps(column))
            {
                keptComparisons[column] = comparisons;
            }
        }

        return new ConstraintProperty(
            next,
            keptComparisons,
            ColRefSet.From(_notNullColumns.ToList().Where(keeps)),
            ColRefSet.From(_constantColumns.ToList().Where(keeps)),
            false);
    }

    private ColRefEquivalenceClasses AddConstantSetClasses(ColRefEquivalenceClasses classes, ColRefTable? colRefs)
    {
        if (colRefs is null)
        {
            return classes;
        }

        var firstByValue = new Dictionary<(SqlType Type, decimal? Number, long? Ticks, string? Text), ColRefId>();
        var induced = classes;
        foreach (var column in _domains.Keys)
        {
            if (colRefs.Get(column).Type is not { } type)
            {
                continue;
            }

            var domain = GetDomain(column);

            (SqlType Type, decimal? Number, long? Ticks, string? Text) key;
            if (domain.Intervals is [var only] && !domain.AllowsNull && IsSingleValued(only))
            {
                key = (type, only.Low.NumericValue, only.Low.TemporalTicks, only.Low.TemporalTicks is null ? only.Low.StringValue : null);
            }
            else if (domain.Intervals.Count == 0 && domain.AllowsNull)
            {
                key = (type, null, null, null);
            }
            else
            {
                continue;
            }

            if (firstByValue.TryGetValue(key, out var first))
            {
                induced = induced.AddEquality(first, column);
            }
            else
            {
                firstByValue[key] = column;
            }
        }

        return induced;
    }
}
