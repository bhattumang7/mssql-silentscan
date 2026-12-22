using SilentScan.Core.Optimizer.Cardinality;
using SilentScan.Core.Optimizer.Ir;

namespace SilentScan.Core.Optimizer.Engine.Cardinality;

internal static partial class CardUtilSql12
{
    public static int AddImpliedJoin(
        int joinType,
        ColRefEquivalenceClasses? given,
        Func<ColRefEquivalenceClasses?> crossProduct,
        ColRefSet leftOutput,
        ColRefSet rightOutput,
        List<ScalarOp> predicates,
        bool countOnly)
    {
        var classes = joinType is >= 2 and <= 5 ? crossProduct() : given;
        if (classes is null)
        {
            return 0;
        }

        var implied = 0;
        foreach (var members in classes.Classes)
        {
            var left = members.Intersect(leftOutput).ToList();
            var right = members.Intersect(rightOutput).ToList();
            if (left.Count == 0 || right.Count == 0)
            {
                continue;
            }

            var leftColumn = left.Min();
            var rightColumn = right.Min();
            if (predicates.Any(p => FirstChildColumn(p) is { } first && (first == leftColumn || first == rightColumn)))
            {
                continue;
            }

            if (!countOnly)
            {
                predicates.Add(new ScaComp(ComparisonOperator.Equal, new ScaColRef(leftColumn), new ScaColRef(rightColumn)));
            }

            implied++;
        }

        return implied;
    }

    private static ColRefId? FirstChildColumn(ScalarOp predicate) => predicate switch
    {
        ScaComp { Left: ScaColRef column } => column.ColRef,
        ScaBetween { Column: ScaColRef column } => column.ColRef,
        ScaInList { Column: ScaColRef column } => column.ColRef,
        ScaIsNull { Child: ScaColRef column } => column.ColRef,
        ScaLike { Column: ScaColRef column } => column.ColRef,
        _ => null,
    };
}
