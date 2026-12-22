using SilentScan.Core.Optimizer.Ir.Operators;

namespace SilentScan.Core.Optimizer.Ir.Normalization;

public static partial class NormalizationRules
{
    private static NormalizationRule Rule(
        int number,
        string name,
        Func<Normalizer, BoundExpression, bool> matches,
        Func<Normalizer, BoundExpression, double> promise,
        Func<Normalizer, BoundExpression, ContextProperties, BoundExpression?>? apply = null,
        bool parallelDataWarehouseOnly = false) => new()
        {
            Number = number,
            Name = name,
            Matches = matches,
            Promise = promise,
            Apply = apply,
            ParallelDataWarehouseOnly = parallelDataWarehouseOnly,
        };

    private static RelationalKind KindOf(BoundExpression expression) => RelationalKinds.Of(expression);

    private static bool Is(BoundExpression expression, int input, RelationalKind kind) => KindOf(expression.Children[input]!) == kind;

    private static Func<Normalizer, BoundExpression, bool> On(RelationalKind kind) => (_, e) => KindOf(e) == kind;

    private static Func<Normalizer, BoundExpression, bool> Under(RelationalKind root, int input, RelationalKind child) =>
        (_, e) => KindOf(e) == root && Is(e, input, child);

    private static Func<Normalizer, BoundExpression, bool> BothInputs(RelationalKind root, RelationalKind child) =>
        (_, e) => KindOf(e) == root && Is(e, 0, child) && Is(e, 1, child);

    private static Func<Normalizer, BoundExpression, bool> ConstantPredicate(RelationalKind root) =>
        (_, e) => KindOf(e) == root && e.Children[^1]?.Operator is BoundConstant;

    private static Func<Normalizer, BoundExpression, bool> EmptyProjectBelow(RelationalKind root) =>
        (_, e) => KindOf(e) == root && Is(e, 0, RelationalKind.Project) && Normalizer.DefinedElements(e.Children[0]!).Count == 0;

    private static bool EmptyProject(Normalizer normalizer, BoundExpression expression) =>
        KindOf(expression) == RelationalKind.Project && Normalizer.DefinedElements(expression).Count == 0;

    private static bool Anything(Normalizer normalizer, BoundExpression expression) => true;

    private const int InnerKind = 0x01;

    private const int LeftSemiKind = 0x02;

    private const int RightSemiKind = 0x04;

    private const int LeftAntiSemiKind = 0x08;

    private const int RightAntiSemiKind = 0x10;

    private const int LeftOuterKind = 0x20;

    private const int RightOuterKind = 0x40;

    private const int FullOuterKind = 0x80;

    private const int AnyJoinKind = 0xFF;

    private const int InnerOrSemiKinds = InnerKind | LeftSemiKind;

    private const int FilteringKinds = InnerKind | LeftSemiKind | LeftAntiSemiKind | LeftOuterKind;

    private const int NormalizedPredicateKinds = FullOuterKind | LeftOuterKind | LeftAntiSemiKind;

    private static int JoinKind(RelationalKind kind) => kind switch
    {
        RelationalKind.Join => InnerKind,
        RelationalKind.LeftSemiJoin => LeftSemiKind,
        RelationalKind.RightSemiJoin => RightSemiKind,
        RelationalKind.LeftAntiSemiJoin => LeftAntiSemiKind,
        RelationalKind.RightAntiSemiJoin => RightAntiSemiKind,
        RelationalKind.LeftOuterJoin => LeftOuterKind,
        RelationalKind.RightOuterJoin => RightOuterKind,
        RelationalKind.FullOuterJoin => FullOuterKind,
        _ => 0,
    };

    private static Func<Normalizer, BoundExpression, bool> Wildcard(int kinds) =>
        (_, e) => e.Operator is JoinOperator && (JoinKind(KindOf(e)) & kinds) != 0;

    private static bool WildcardFilteredConstant(Normalizer normalizer, BoundExpression expression) =>
        Wildcard(InnerOrSemiKinds)(normalizer, expression) && Is(expression, 0, RelationalKind.Select)
        && Is(expression.Children[0]!, 0, RelationalKind.ConstantTable);

    private static bool SemiJoinBelowFilter(Normalizer normalizer, BoundExpression expression) =>
        KindOf(expression) == RelationalKind.Select
        && KindOf(expression.Children[0]!) is RelationalKind.LeftSemiJoin or RelationalKind.LeftAntiSemiJoin;

    private static bool FilteredGroupByOverGet(Normalizer normalizer, BoundExpression expression) =>
        KindOf(expression) == RelationalKind.Select && Is(expression, 0, RelationalKind.GroupBy)
        && Is(expression.Children[0]!, 0, RelationalKind.Get);

    private static bool ProjectOverGetBelowFilter(Normalizer normalizer, BoundExpression expression) =>
        KindOf(expression) == RelationalKind.Select && Is(expression, 0, RelationalKind.Project)
        && Is(expression.Children[0]!, 0, RelationalKind.Get);

    private static Func<Normalizer, BoundExpression, double> Fixed(double promise) => (_, _) => promise;

    private static double Unread(Normalizer normalizer, BoundExpression expression) =>
        throw new NotSupportedException($"the promise of a normalization rule over {KindOf(expression)}");

    private static double EmptyGroup(Normalizer normalizer, BoundExpression expression) =>
        normalizer.IsEmptyWithoutSideEffects(expression) ? 500 : 0;

    private static Func<Normalizer, BoundExpression, double> EmptyInput(int input) =>
        (n, e) => n.IsEmptyWithoutSideEffects(e.Children[input]!) ? 500 : 0;

    private static Func<Normalizer, BoundExpression, double> AnyEmptyInput(double promise) =>
        (n, e) => e.Children.Any(child => n.IsEmptyWithoutSideEffects(child!)) ? promise : 0;

    private static double OneEmptyInput(Normalizer normalizer, BoundExpression expression) =>
        !normalizer.IsEmptyWithoutSideEffects(expression)
        && (normalizer.IsEmptyWithoutSideEffects(expression.Children[0]!) || normalizer.IsEmptyWithoutSideEffects(expression.Children[1]!))
            ? 500
            : 0;

    private static Func<Normalizer, BoundExpression, double> SubqueryIn(double promise, params int[] inputs) =>
        (_, e) => inputs.Any(input => Normalizer.HasSubquery(e.Children[input])) ? promise : 0;

    private static Func<Normalizer, BoundExpression, double> NoSubqueryFilter(double promise) =>
        (_, e) => Normalizer.HasSubquery(e.Children[1]) ? 0 : promise;

    private static double CursorFetch(Normalizer normalizer, BoundExpression expression) =>
        normalizer.Settings.CursorFetchUnionStrategy ? Unread(normalizer, expression) : 0;

    private static double ExternalPruning(Normalizer normalizer, BoundExpression expression) =>
        normalizer.Settings.ExternalPartitionElimination ? Unread(normalizer, expression) : 0;

    private static double NoGroupingColumns(Normalizer normalizer, BoundExpression expression) =>
        ((GroupByOperator)expression.Operator).Grouping.Count == 0 ? 500 : 0;

    private static double OneRowSource(Normalizer normalizer, BoundExpression expression)
    {
        for (var input = 0; input < 2; input++)
        {
            var child = expression.Children[input]!;
            if (normalizer.OutputColumns(child).IsEmpty && normalizer.MaximumRows(child) <= 1.0)
            {
                return 200;
            }
        }

        return 0;
    }

    private static double ImpliedNotNull(Normalizer normalizer, BoundExpression expression) =>
        normalizer.Settings.ImpliedNotNullFeature
        && (normalizer.Session.Settings.CompatibilityLevel >= 170 || normalizer.Settings.OptimizerFixes)
            ? Unread(normalizer, expression)
            : 0;
}
