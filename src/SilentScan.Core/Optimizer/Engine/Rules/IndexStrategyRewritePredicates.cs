using SilentScan.Core.Optimizer.Ir;
using SilentScan.Core.TypeInference;

namespace SilentScan.Core.Optimizer.Engine.Rules;

public sealed record IndexStrategyRewriteRequest(
    int ComparisonType,
    IndexStrategyOperand ColumnSide,
    IndexStrategyOperand OtherSide,
    IReadOnlyList<ColRefId> CandidateColumns,
    int CompatibilityLevel);

public sealed record IndexStrategyRewrite(bool Replaces, IReadOnlyList<IndexStrategyConjunct> Conjuncts);

public sealed class IndexStrategyRewriteSink
{
    private readonly List<List<SortedSet<int>?>?> _groups = [];

    public IndexStrategyRewriteSink(List<IndexStrategyConjunct> conjuncts, List<int> sources)
    {
        Conjuncts = conjuncts;
        Sources = sources;
    }

    public List<IndexStrategyConjunct> Conjuncts { get; }

    public List<int> Sources { get; }

    public IReadOnlyList<IReadOnlyList<IReadOnlySet<int>?>?> Groups =>
        _groups.Select(static group => (IReadOnlyList<IReadOnlySet<int>?>?)group).ToList();

    internal void Record(int position, int rule, int conjunct)
    {
        while (_groups.Count <= position)
        {
            _groups.Add(null);
        }

        var group = _groups[position] ??= [];
        while (group.Count <= rule)
        {
            group.Add(null);
        }

        (group[rule] ??= []).Add(conjunct);
    }
}

public static class IndexStrategyRewritePredicates
{
    private const int ComparisonOperator = 0x64;
    private const int LogicalOperator = 0x59;
    private const int AndKind = 0;
    private const int ColumnMember = 1;
    private const int FirstExpressionMember = 2;
    private const int SecondExpressionMember = 3;
    private const int ConstantMember = 4;
    private const int ExpressionValueMember = 5;

    public static void Generate(IndexStrategyConstructorInput input, IndexStrategyRewriteSink sink, int position)
    {
        ArgumentNullException.ThrowIfNull(input);
        ArgumentNullException.ThrowIfNull(sink);

        var conjunct = sink.Conjuncts[position];
        if (conjunct.OperatorId != ComparisonOperator
            || conjunct.ComparisonType is not (1 or 2 or 3 or 4 or 6)
            || conjunct.Values.Count < 2
            || SelectSides(conjunct, conjunct.ComparisonType.Value) is not { } selected)
        {
            return;
        }

        var candidates = Candidates(input.Table, selected.ColumnSide);
        if (candidates.Count == 0)
        {
            return;
        }

        var rewrites = input.ImplicationRules(new IndexStrategyRewriteRequest(
            selected.ComparisonType,
            selected.ColumnSide,
            selected.OtherSide,
            candidates,
            input.Context.CompatibilityLevel));
        for (var rule = 0; rule < rewrites.Count; rule++)
        {
            var rewrite = rewrites[rule];
            if (!AllColumnsIndexed(input.Table, rewrite))
            {
                continue;
            }

            foreach (var added in rewrite.Conjuncts.SelectMany(Split))
            {
                Append(input, sink, position, rule, rewrite.Replaces, added);
            }
        }
    }

    public static bool AllColumnsIndexed(IndexStrategyTableFacts table, IndexStrategyRewrite rewrite)
    {
        ArgumentNullException.ThrowIfNull(table);
        ArgumentNullException.ThrowIfNull(rewrite);

        var indexed = table.IndexedColumns.Union(table.SecondIndexedColumns);
        var found = false;
        foreach (var column in rewrite.Conjuncts.SelectMany(static conjunct => conjunct.UsedColumns))
        {
            if (!column.OwnedByTable)
            {
                continue;
            }

            if (!indexed.Contains(column.Column))
            {
                return false;
            }

            found = true;
        }

        return found;
    }

    private static void Append(
        IndexStrategyConstructorInput input,
        IndexStrategyRewriteSink sink,
        int position,
        int rule,
        bool replaces,
        IndexStrategyConjunct added)
    {
        var existing = sink.Conjuncts.Count;
        for (var i = 0; i < sink.Conjuncts.Count; i++)
        {
            if (input.ConjunctsMatch(added, sink.Conjuncts[i]))
            {
                existing = i;
            }
        }

        if (existing == sink.Conjuncts.Count)
        {
            sink.Conjuncts.Add(added);
            sink.Sources.Add(position);
        }

        if (replaces)
        {
            sink.Record(position, rule, existing);
        }
    }

    private static IEnumerable<IndexStrategyConjunct> Split(IndexStrategyConjunct conjunct) =>
        conjunct.OperatorId == LogicalOperator && conjunct.LogicalKind == AndKind
            ? conjunct.Operands.SelectMany(Split)
            : [conjunct];

    private static (int ComparisonType, IndexStrategyOperand ColumnSide, IndexStrategyOperand OtherSide)? SelectSides(
        IndexStrategyConjunct conjunct,
        int comparisonType)
    {
        var first = conjunct.Values[0];
        var second = conjunct.Values[1];
        if (first.MemberKind == 0 || second.MemberKind == 0)
        {
            return null;
        }

        var firstIsColumnSide = first.MemberKind is ColumnMember or FirstExpressionMember or SecondExpressionMember;
        var column = firstIsColumnSide ? first : second;
        var other = firstIsColumnSide ? second : first;
        var otherAllowed = other.MemberKind is ConstantMember or ExpressionValueMember;
        var accepted = column.MemberKind switch
        {
            ColumnMember or SecondExpressionMember => otherAllowed,
            FirstExpressionMember => column.Type is { Category: SqlTypeCategory.Bit }
                ? other.MemberKind == ConstantMember && comparisonType == OperatorTypeCallbacks.EqualKind
                : otherAllowed,
            _ => false,
        };
        if (!accepted)
        {
            return null;
        }

        return second.MemberKind is ConstantMember or ExpressionValueMember
            ? (comparisonType, first, second)
            : (IndexStrategySimpleCompare.Reverse(comparisonType), second, first);
    }

    private static List<ColRefId> Candidates(IndexStrategyTableFacts table, IndexStrategyOperand columnSide)
    {
        var candidates = new List<ColRefId>();
        if (columnSide.Column is not { OwnedByTable: true } column || !table.Columns.Contains(column.Column))
        {
            return candidates;
        }

        if (columnSide.MemberKind != ColumnMember
            && (table.IndexedColumns.Contains(column.Column) || table.SecondIndexedColumns.Contains(column.Column)))
        {
            candidates.Add(column.Column);
        }

        var columns = ColRefSet.Empty.Add(column.Column);
        foreach (var entry in table.ComputedColumnMap)
        {
            if (entry.UsedColumns.Equals(columns))
            {
                candidates.Add(entry.Column);
            }
        }

        return candidates;
    }
}
