using SilentScan.Core.Optimizer.Ir;

namespace SilentScan.Core.Optimizer.Engine.Rules;

public sealed class IndexStrategyConjunctSets
{
    public ColRefSet ReferencedColumns { get; internal set; }

    public ColRefSet SargableColumns { get; internal set; }

    public ColRefSet EqualityColumns { get; internal set; }

    public ColRefSet SecondEqualityColumns { get; internal set; }

    public ColRefSet KindFiveColumns { get; internal set; }

    public ColRefSet OtherColumns { get; internal set; }

    public SortedSet<int> RedundantNotNullConjuncts { get; } = [];

    public SortedSet<int> OriginalConjuncts { get; } = [];

    public SortedDictionary<int, uint> DisjunctCounts { get; } = [];

    public bool ReferencesBookmark { get; internal set; }
}

public sealed record IndexStrategyConjunctSetInput(
    IReadOnlyList<IndexStrategyConjunct> Conjuncts,
    IReadOnlyList<IndexStrategyPredicateInfo> Infos,
    ColRefSet ReferencedColumns,
    IReadOnlySet<int>? ResidualConjuncts,
    ColRefId? BookmarkColumn,
    bool TrackNullRejection);

public static class IndexStrategyConjunctAnalysis
{
    private const int ComparisonOperator = 0x64;
    private const int ConstantOperator = 0x62;
    private const int LogicalOperator = 0x59;
    private const int AndKind = 0;
    private const int OrKind = 2;
    private const int NotEqualComparison = 5;
    private const int IsNotComparison = 0x25;
    private const int FirstRangeComparison = 1;
    private const int SecondRangeComparison = 4;
    private const int DefaultKind = 1;
    private const int EqualityKind = 2;
    private const int FirstSargableKind = 2;
    private const int LastSargableKind = 9;
    private const int DisjunctionKind = 8;
    private const int DisjunctCountKind = 5;

    public static bool IsNotNullTest(IndexStrategyConjunct conjunct)
    {
        ArgumentNullException.ThrowIfNull(conjunct);

        return conjunct.Arity == 2
            && conjunct.OperatorId == ComparisonOperator
            && conjunct.ComparisonType == IsNotComparison
            && (conjunct.FirstOperandIsNullConstant || conjunct.SecondOperandIsNullConstant);
    }

    public static bool IsNullConstant(int operatorId, byte constantState) =>
        operatorId == ConstantOperator && constantState == 3;

    public static IndexStrategyConjunct RewriteNotEqual(IndexStrategyConjunct conjunct, bool hasSeekSpecification)
    {
        ArgumentNullException.ThrowIfNull(conjunct);

        if (hasSeekSpecification
            || conjunct.OperatorId != ComparisonOperator
            || conjunct.ComparisonType != NotEqualComparison)
        {
            return conjunct;
        }

        return conjunct with
        {
            OperatorId = LogicalOperator,
            ComparisonType = null,
            LogicalKind = OrKind,
            Arity = 2,
            FirstOperandIsNullConstant = false,
            SecondOperandIsNullConstant = false,
            Values = [],
            Operands =
            [
                conjunct with { ComparisonType = FirstRangeComparison },
                conjunct with { ComparisonType = SecondRangeComparison },
            ],
        };
    }

    public static IndexStrategyPredicateInfo Analyze(
        IndexStrategyConjunct conjunct,
        int position,
        int originalCount,
        ColRefSet seekSpecificationColumns,
        bool analyzeMultipleIntervals,
        Func<IndexStrategyConjunct, IndexStrategyColumnRef, IndexStrategyPredicateInfo, IndexStrategyPredicateInfo> intervalPredicate)
    {
        ArgumentNullException.ThrowIfNull(conjunct);
        ArgumentNullException.ThrowIfNull(intervalPredicate);

        var info = new IndexStrategyPredicateInfo(DefaultKind, 0);
        if (position >= originalCount)
        {
            info = info with { Marks = IndexStrategyPredicateInfo.Implied };
        }

        var columns = ColRefSet.Empty;
        var count = 0;
        var referencesSpecification = false;
        IndexStrategyColumnRef? single = null;
        foreach (var column in conjunct.UsedColumns)
        {
            if (IndexStrategyColumnAnalysis.IsPredicateColumn(column) && column.OwnedByTable)
            {
                single = column;
                if (!columns.Contains(column.Column))
                {
                    count++;
                    columns = columns.Add(column.Column);
                }
            }
            else if (!referencesSpecification)
            {
                referencesSpecification = seekSpecificationColumns.Contains(column.Column);
            }
        }

        var marks = (byte)(info.Marks & ~IndexStrategyPredicateInfo.ReferencesSeekSpecification);
        if (referencesSpecification)
        {
            marks |= IndexStrategyPredicateInfo.ReferencesSeekSpecification;
        }

        info = info with { Kind = DefaultKind, Column = 0, Marks = marks, Columns = columns };

        if (count > 1)
        {
            return analyzeMultipleIntervals ? AnalyzeMultipleIntervals(conjunct, count, info) : info;
        }

        return count == 1 && single is { IsComparableType: true }
            ? intervalPredicate(conjunct, single, info)
            : info;
    }

    public static IndexStrategyPredicateInfo AnalyzeMultipleIntervals(
        IndexStrategyConjunct conjunct,
        int columnCount,
        IndexStrategyPredicateInfo info)
    {
        ArgumentNullException.ThrowIfNull(conjunct);
        ArgumentNullException.ThrowIfNull(info);

        if (conjunct.OperatorId != LogicalOperator || conjunct.LogicalKind != OrKind)
        {
            return info;
        }

        foreach (var disjunct in conjunct.Operands)
        {
            if (disjunct.OperatorId == ComparisonOperator)
            {
                continue;
            }

            if (disjunct.OperatorId != LogicalOperator
                || disjunct.LogicalKind != AndKind
                || disjunct.Operands.Count > columnCount
                || disjunct.Operands.Count > 1 && disjunct.Operands.Any(static item => item.OperatorId != ComparisonOperator))
            {
                return info;
            }
        }

        return info with { Kind = DisjunctionKind };
    }

    public static IndexStrategyConjunctSets BuildColumnSets(IndexStrategyConjunctSetInput input)
    {
        ArgumentNullException.ThrowIfNull(input);

        var sets = new IndexStrategyConjunctSets { ReferencedColumns = input.ReferencedColumns };
        var nullRejected = ColRefSet.Empty;
        for (var i = 0; i < input.Conjuncts.Count; i++)
        {
            var info = input.Infos[i];
            if (input.ResidualConjuncts is null || input.ResidualConjuncts.Contains(i))
            {
                sets.ReferencedColumns = sets.ReferencedColumns.Union(info.Columns);
            }

            if (info.Kind is < FirstSargableKind or > LastSargableKind or DisjunctionKind)
            {
                continue;
            }

            AddSargableColumn(input, sets, input.Conjuncts[i], info, ref nullRejected);
        }

        if (input.TrackNullRejection)
        {
            ClassifyNotNullTests(input, sets, nullRejected);
        }

        CountDisjuncts(input, sets);

        for (var i = 0; i < input.Conjuncts.Count; i++)
        {
            if ((input.Infos[i].Marks & IndexStrategyPredicateInfo.Implied) == 0)
            {
                sets.OriginalConjuncts.Add(i);
            }
        }

        return sets;
    }

    public static List<int> SortBySelectivity(IReadOnlyList<IndexStrategyConjunct> conjuncts)
    {
        ArgumentNullException.ThrowIfNull(conjuncts);

        var comparer = Comparer<double>.Create(static (left, right) =>
        {
            if (right > left)
            {
                return -1;
            }

            return left > right ? 1 : 0;
        });

        return Enumerable.Range(0, conjuncts.Count)
            .OrderBy(i => conjuncts[i].EstimatedRows, comparer)
            .ToList();
    }

    public static void CollectSeekWarnings(
        IReadOnlyList<IndexStrategyConjunct> conjuncts,
        long tableRows,
        IList<IndexStrategySeekWarning> warnings)
    {
        ArgumentNullException.ThrowIfNull(conjuncts);
        ArgumentNullException.ThrowIfNull(warnings);

        foreach (var conjunct in conjuncts)
        {
            for (var i = 0; i < (int)conjunct.Arity && i < conjunct.Arguments.Count; i++)
            {
                var argument = conjunct.Arguments[i];
                if (!argument.PreventsSeek)
                {
                    continue;
                }

                var warning = warnings.FirstOrDefault(entry =>
                    entry.ColumnKey == argument.ColumnKey
                    && string.Equals(entry.ExpressionText, argument.ExpressionText, StringComparison.Ordinal));
                if (warning is null)
                {
                    warning = new IndexStrategySeekWarning(argument.ColumnKey, argument.ExpressionText);
                    warnings.Add(warning);
                }

                warning.EstimatedRows = conjunct.EstimatedRows;
                warning.TableRows = tableRows;
            }
        }
    }

    private static void AddSargableColumn(
        IndexStrategyConjunctSetInput input,
        IndexStrategyConjunctSets sets,
        IndexStrategyConjunct conjunct,
        IndexStrategyPredicateInfo info,
        ref ColRefSet nullRejected)
    {
        var column = new ColRefId(info.Column);
        sets.SargableColumns = sets.SargableColumns.Add(column);
        if (input.BookmarkColumn == column)
        {
            sets.ReferencesBookmark = true;
        }

        var isNotNull = IsNotNullTest(conjunct);
        if ((info.Marks & IndexStrategyPredicateInfo.SkipsOtherColumnSet) == 0 && !(input.TrackNullRejection && isNotNull))
        {
            sets.OtherColumns = sets.OtherColumns.Add(column);
        }

        if (info.Kind == EqualityKind)
        {
            sets.EqualityColumns = sets.EqualityColumns.Add(column);
            if ((info.Marks & IndexStrategyPredicateInfo.AddsSecondEquality) != 0)
            {
                sets.SecondEqualityColumns = sets.SecondEqualityColumns.Add(column);
            }
        }

        if (info.Kind == DisjunctCountKind)
        {
            sets.KindFiveColumns = sets.KindFiveColumns.Add(column);
        }

        if (!input.TrackNullRejection || isNotNull)
        {
            return;
        }

        var rejects = conjunct.NullRejectingColumns.Any(rejected =>
            IndexStrategyColumnAnalysis.IsNullRejectedCandidate(rejected)
            && rejected.OwnedByTable
            && rejected.Column == column);
        if (rejects)
        {
            nullRejected = nullRejected.Add(column);
        }
    }

    private static void ClassifyNotNullTests(
        IndexStrategyConjunctSetInput input,
        IndexStrategyConjunctSets sets,
        ColRefSet nullRejected)
    {
        for (var i = 0; i < input.Conjuncts.Count; i++)
        {
            if (!IsNotNullTest(input.Conjuncts[i]))
            {
                continue;
            }

            var column = new ColRefId(input.Infos[i].Column);
            if (nullRejected.Contains(column))
            {
                sets.RedundantNotNullConjuncts.Add(i);
            }
            else
            {
                sets.OtherColumns = sets.OtherColumns.Add(column);
            }
        }
    }

    private static void CountDisjuncts(IndexStrategyConjunctSetInput input, IndexStrategyConjunctSets sets)
    {
        for (var i = 0; i < input.Conjuncts.Count; i++)
        {
            var info = input.Infos[i];
            if (info.Kind != DisjunctCountKind || sets.EqualityColumns.Contains(new ColRefId(info.Column)))
            {
                continue;
            }

            var previous = sets.DisjunctCounts.GetValueOrDefault(info.Column);
            sets.DisjunctCounts[info.Column] = Math.Max(previous, input.Conjuncts[i].Arity);
        }
    }
}
