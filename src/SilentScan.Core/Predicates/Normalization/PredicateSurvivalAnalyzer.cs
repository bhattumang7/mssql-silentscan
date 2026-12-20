using Microsoft.SqlServer.TransactSql.ScriptDom;
using SilentScan.Core.Common;
using SilentScan.Core.TypeInference;
using static SilentScan.Core.Predicates.Normalization.NumericLiteralFolding;

namespace SilentScan.Core.Predicates.Normalization;

public static class PredicateSurvivalAnalyzer
{
    public readonly record struct ColumnFacts(
        bool? IsNotNull, bool? CollationGuaranteesDistinctLiterals, bool IsLegacyLargeObject = false, bool IsApproximateNumeric = false,
        bool CollationGuaranteesDistinctAsciiLiterals = false, bool LikeAgreesWithAsciiEquality = false,
        bool ComparesNumbersByConversion = false, bool ComparesNumbersApproximately = false, SqlType? ValueType = null);

    public static IReadOnlySet<TSqlFragment> FindDeadComparisons(
        BooleanExpression? searchCondition, Func<ColumnReferenceExpression, ColumnFacts> resolveColumnFacts)
    {
        var dead = new HashSet<TSqlFragment>();
        if (searchCondition is not null)
        {
            MarkDead(searchCondition, resolveColumnFacts, dead);
        }

        return dead;
    }

    public static bool IsUnsatisfiable(BooleanExpression? searchCondition, Func<ColumnReferenceExpression, ColumnFacts> resolveColumnFacts) =>
        searchCondition is not null && Classify(searchCondition, resolveColumnFacts).NeverTrue;

    public static bool IsAlwaysTrue(BooleanExpression searchCondition, Func<ColumnReferenceExpression, ColumnFacts> resolveColumnFacts) =>
        Classify(searchCondition, resolveColumnFacts).AlwaysTrue;

    public static bool IsTautology(IReadOnlyList<BooleanExpression> orMembers, Func<ColumnReferenceExpression, ColumnFacts> resolveColumnFacts) =>
        orMembers.Count > 0
        && (orMembers.Any(member => Classify(member, resolveColumnFacts).AlwaysTrue)
            || DetectTautology(
                [.. orMembers.SelectMany(member => Flatten(member, BooleanBinaryExpressionType.Or))], resolveColumnFacts));

    private readonly record struct ColumnKey(string Qualifier, string Name, string? Wrapper = null);

    private static (bool NeverTrue, bool AlwaysTrue, bool AlwaysFalse) Classify(
        BooleanExpression node, Func<ColumnReferenceExpression, ColumnFacts> resolveColumnFacts)
    {
        switch (node)
        {
            case BooleanParenthesisExpression paren:
                return Classify(paren.Expression, resolveColumnFacts);

            case BooleanBinaryExpression { BinaryExpressionType: BooleanBinaryExpressionType.And }:
            {
                var conjuncts = Flatten(node, BooleanBinaryExpressionType.And);
                var verdicts = conjuncts.Select(c => Classify(c, resolveColumnFacts)).ToList();

                var (contradiction, contradictionColumnConfirmedNotNull) = DetectContradiction(conjuncts, resolveColumnFacts);
                var neverTrue = verdicts.Any(v => v.NeverTrue) || contradiction;

                if (neverTrue)
                {

                    var alwaysFalse = verdicts.Any(v => v.AlwaysFalse) || (contradiction && contradictionColumnConfirmedNotNull);
                    return (true, false, alwaysFalse);
                }

                return (false, verdicts.All(v => v.AlwaysTrue), false);
            }

            case BooleanBinaryExpression { BinaryExpressionType: BooleanBinaryExpressionType.Or }:
            {
                var disjuncts = Flatten(node, BooleanBinaryExpressionType.Or);
                var verdicts = disjuncts.Select(d => Classify(d, resolveColumnFacts)).ToList();

                var alwaysTrue = verdicts.Any(v => v.AlwaysTrue) || DetectTautology(disjuncts, resolveColumnFacts);
                if (alwaysTrue)
                {
                    return (false, true, false);
                }

                return (verdicts.All(v => v.NeverTrue), false, false);
            }

            case BooleanNotExpression not:
            {
                var (_, yAlwaysTrue, yAlwaysFalse) = Classify(not.Expression, resolveColumnFacts);

                return (yAlwaysTrue, yAlwaysFalse, yAlwaysTrue);
            }

            case BooleanTernaryExpression { TernaryExpressionType: BooleanTernaryExpressionType.Between } between:
                return ClassifyBetween(between, resolveColumnFacts);

            case BooleanComparisonExpression cmp:
                return ClassifyConstantComparison(cmp);

            default:
                return (false, false, false);
        }
    }

    private static void MarkAbsorbedDisjunctions(IReadOnlyList<BooleanExpression> conjuncts, HashSet<TSqlFragment> dead)
    {
        foreach (var disjunction in conjuncts.Where(c => c is BooleanBinaryExpression { BinaryExpressionType: BooleanBinaryExpressionType.Or }))
        {
            var alternatives = Flatten(disjunction, BooleanBinaryExpressionType.Or);
            if (alternatives.Any(alternative => conjuncts.Any(conjunct => !ReferenceEquals(conjunct, disjunction) && SamePredicate(conjunct, alternative))))
            {
                MarkAllLeavesDead(disjunction, dead);
            }
        }
    }

    private static void MarkAbsorbedConjunctions(IReadOnlyList<BooleanExpression> disjuncts, HashSet<TSqlFragment> dead)
    {
        foreach (var conjunction in disjuncts.Where(d => Unwrap(d) is BooleanBinaryExpression { BinaryExpressionType: BooleanBinaryExpressionType.And }))
        {
            var members = Flatten(Unwrap(conjunction), BooleanBinaryExpressionType.And);
            if (members.Any(member => disjuncts.Any(disjunct => !ReferenceEquals(disjunct, conjunction) && SamePredicate(disjunct, member))))
            {
                MarkAllLeavesDead(conjunction, dead);
            }
        }
    }

    private static BooleanExpression Unwrap(BooleanExpression expression) =>
        expression is BooleanParenthesisExpression parenthesis ? Unwrap(parenthesis.Expression) : expression;

    private static void MarkSubsumedDisjuncts(
        IReadOnlyList<BooleanExpression> disjuncts, Func<ColumnReferenceExpression, ColumnFacts> resolveColumnFacts, HashSet<TSqlFragment> dead)
    {
        var byColumn = new Dictionary<ColumnKey, List<(BooleanExpression Node, LiteralConstraint Constraint)>>();
        foreach (var disjunct in disjuncts)
        {
            if (disjunct is not BooleanComparisonExpression cmp
                || TryGetLiteralConstraint(cmp) is not { Numeric: not null } constraint)
            {
                continue;
            }

            if (!byColumn.TryGetValue(constraint.Column, out var list))
            {
                byColumn[constraint.Column] = list = [];
            }

            list.Add((disjunct, constraint));
        }

        foreach (var group in byColumn.Values.Where(g => g.Count > 1))
        {
            var trusted = ComparedOperand.TrustedNumbers(
                group,
                member => member.Constraint.Numeric!.Value,
                member => member.Constraint.IsInteger,
                ComparedOperand.ComparisonOf(group[0].Constraint.Operand, resolveColumnFacts));
            NumericValueRangeSet? coveredSoFar = null;
            foreach (var (node, constraint) in trusted)
            {
                var range = ToRangeSet(constraint.Op, constraint.Numeric!.Value);
                if (coveredSoFar is not null && range.IsSubsetOf(coveredSoFar))
                {
                    dead.Add(node);
                }

                coveredSoFar = coveredSoFar is null ? range : coveredSoFar.Union(range);
            }
        }
    }

    private static bool SamePredicate(BooleanExpression left, BooleanExpression right)
    {
        if (left is BooleanComparisonExpression a && right is BooleanComparisonExpression b
            && a.ComparisonType == b.ComparisonType)
        {
            return SameScalar(a.FirstExpression, b.FirstExpression) && SameScalar(a.SecondExpression, b.SecondExpression)
                || a.ComparisonType == BooleanComparisonType.Equals
                && SameScalar(a.FirstExpression, b.SecondExpression) && SameScalar(a.SecondExpression, b.FirstExpression);
        }

        return left is BooleanIsNullExpression leftNull && right is BooleanIsNullExpression rightNull
            && leftNull.IsNot == rightNull.IsNot
            && SameScalar(leftNull.Expression, rightNull.Expression);
    }

    private static bool SameScalar(ScalarExpression left, ScalarExpression right) => (left, right) switch
    {
        (PrimaryExpression leftPrimary, PrimaryExpression rightPrimary)
            when !string.Equals(leftPrimary.Collation?.Value, rightPrimary.Collation?.Value, StringComparison.OrdinalIgnoreCase) => false,
        (ColumnReferenceExpression { MultiPartIdentifier.Identifiers: { } leftIds }, ColumnReferenceExpression { MultiPartIdentifier.Identifiers: { } rightIds }) =>
            leftIds.Count == rightIds.Count && leftIds.Zip(rightIds).All(pair => string.Equals(pair.First.Value, pair.Second.Value, StringComparison.Ordinal)),
        (VariableReference leftVariable, VariableReference rightVariable) => string.Equals(leftVariable.Name, rightVariable.Name, StringComparison.Ordinal),
        (IntegerLiteral leftLiteral, IntegerLiteral rightLiteral) => string.Equals(leftLiteral.Value, rightLiteral.Value, StringComparison.Ordinal),
        (NumericLiteral leftLiteral, NumericLiteral rightLiteral) => string.Equals(leftLiteral.Value, rightLiteral.Value, StringComparison.Ordinal),
        (MoneyLiteral leftLiteral, MoneyLiteral rightLiteral) => string.Equals(leftLiteral.Value, rightLiteral.Value, StringComparison.Ordinal),
        _ => false,
    };

    private static void MarkDead(BooleanExpression node, Func<ColumnReferenceExpression, ColumnFacts> resolveColumnFacts, HashSet<TSqlFragment> dead)
    {
        var (neverTrue, alwaysTrue, _) = Classify(node, resolveColumnFacts);
        if (neverTrue || alwaysTrue)
        {
            MarkAllLeavesDead(node, dead);
            return;
        }

        switch (node)
        {
            case BooleanParenthesisExpression paren:
                MarkDead(paren.Expression, resolveColumnFacts, dead);
                break;

            case BooleanBinaryExpression { BinaryExpressionType: BooleanBinaryExpressionType.And }:
                var conjuncts = Flatten(node, BooleanBinaryExpressionType.And);
                MarkAbsorbedDisjunctions(conjuncts, dead);
                foreach (var c in conjuncts)
                {
                    MarkDead(c, resolveColumnFacts, dead);
                }

                break;

            case BooleanBinaryExpression { BinaryExpressionType: BooleanBinaryExpressionType.Or }:
                var disjuncts = Flatten(node, BooleanBinaryExpressionType.Or);
                MarkAbsorbedConjunctions(disjuncts, dead);
                MarkSubsumedDisjuncts(disjuncts, resolveColumnFacts, dead);
                foreach (var d in disjuncts)
                {
                    MarkDead(d, resolveColumnFacts, dead);
                }

                break;

            case BooleanNotExpression:

                break;

            default:
                break;
        }
    }

    private static List<BooleanExpression> Flatten(BooleanExpression node, BooleanBinaryExpressionType type)
    {
        var result = new List<BooleanExpression>();
        void Walk(BooleanExpression n)
        {
            while (n is BooleanParenthesisExpression paren)
            {
                n = paren.Expression;
            }

            if (n is BooleanBinaryExpression { } bin && bin.BinaryExpressionType == type)
            {
                Walk(bin.FirstExpression);
                Walk(bin.SecondExpression);
            }
            else
            {
                result.Add(n);
            }
        }

        Walk(node);
        return result;
    }

    private static void MarkAllLeavesDead(BooleanExpression node, HashSet<TSqlFragment> dead)
    {
        switch (node)
        {
            case BooleanParenthesisExpression paren:
                MarkAllLeavesDead(paren.Expression, dead);
                break;
            case BooleanBinaryExpression bin:
                MarkAllLeavesDead(bin.FirstExpression, dead);
                MarkAllLeavesDead(bin.SecondExpression, dead);
                break;
            case BooleanNotExpression not:
                MarkAllLeavesDead(not.Expression, dead);
                break;
            default:
                dead.Add(node);
                break;
        }
    }

    private static (bool, bool, bool) ClassifyBetween(
        BooleanTernaryExpression between, Func<ColumnReferenceExpression, ColumnFacts> resolveColumnFacts)
    {
        if (TryGetNumericLiteral(between.SecondExpression) is { } lower
            && TryGetNumericLiteral(between.ThirdExpression) is { } upper
            && lower > upper
            && !ComparedOperand.CanDifferBetweenEvaluations(between.FirstExpression)
            && ComparedOperand.TrustedNumbers(
                [(Value: lower, Literal: between.SecondExpression), (Value: upper, Literal: between.ThirdExpression)],
                bound => bound.Value,
                bound => IsIntegerSpelling(bound.Literal),
                ComparedOperand.ComparisonOf(between.FirstExpression, resolveColumnFacts)).Count == 2)
        {

            var alwaysFalse = between.FirstExpression is ColumnReferenceExpression colRef
                && resolveColumnFacts(colRef).IsNotNull == true;
            return (true, false, alwaysFalse);
        }

        return (false, false, false);
    }

    private static (bool, bool, bool) ClassifyConstantComparison(BooleanComparisonExpression cmp)
    {
        var op = CmpOpHelper.ToCmpOp(cmp.ComparisonType);
        if (op is null)
        {
            return (false, false, false);
        }

        var result = EvaluateConstantComparison(cmp, op.Value);

        if (result == false)
        {
            return (true, false, true);
        }

        return (false, result == true, false);
    }

    private static bool? EvaluateConstantComparison(BooleanComparisonExpression comparison, CmpOp op)
    {
        if (TryGetNumericLiteral(comparison.FirstExpression) is { } leftNumber
            && TryGetNumericLiteral(comparison.SecondExpression) is { } rightNumber)
        {
            return EvaluateNumeric(op, leftNumber, rightNumber);
        }

        if (TryGetStringLiteral(comparison.FirstExpression) is { } leftString
            && TryGetStringLiteral(comparison.SecondExpression) is { } rightString)
        {
            return EvaluateString(op, leftString, rightString);
        }

        return null;
    }

    private static bool EvaluateNumeric(CmpOp op, decimal a, decimal b) => op switch
    {
        CmpOp.Eq => a == b,
        CmpOp.Ne => a != b,
        CmpOp.Lt => a < b,
        CmpOp.Le => a <= b,
        CmpOp.Gt => a > b,
        CmpOp.Ge => a >= b,
        _ => false,
    };

    private static bool? EvaluateString(CmpOp op, string a, string b) => op switch
    {
        CmpOp.Eq => LiteralsAreEqual(a, b),
        CmpOp.Ne => !LiteralsAreEqual(a, b),
        _ => null,
    };

    private static bool? LiteralsAreEqual(string a, string b)
    {
        var left = a.TrimEnd(' ');
        var right = b.TrimEnd(' ');
        if (string.Equals(left, right, StringComparison.Ordinal))
        {
            return true;
        }

        return left.All(char.IsAsciiLetterOrDigit) && right.All(char.IsAsciiLetterOrDigit)
            && !string.Equals(left, right, StringComparison.OrdinalIgnoreCase)
            ? false
            : null;
    }

    private static ColumnKey? TryGetColumnKey(ScalarExpression expr)
    {
        if (expr is ColumnReferenceExpression { MultiPartIdentifier.Identifiers: { Count: > 0 } ids } column)
        {
            return new ColumnKey(
                string.Join(".", ids.Take(ids.Count - 1).Select(i => i.Value.ToLowerInvariant())),
                ids[^1].Value.ToLowerInvariant(),
                column.Collation is { } collation ? "COLLATE " + collation.Value.ToLowerInvariant() : null);
        }

        if (TryGetWrappedColumnOperand(expr) is not { } wrapped
            || ComparedOperand.CanDifferBetweenEvaluations(expr)
            || TryGetColumnKey(wrapped) is not { } innerKey)
        {
            return null;
        }

        return innerKey with { Wrapper = FragmentTextRenderer.Render(expr) };
    }

    private static ColumnReferenceExpression? TryGetBareColumnReference(ScalarExpression expr)
    {
        if (expr is ColumnReferenceExpression colRef)
        {
            return colRef;
        }

        return TryGetWrappedColumnOperand(expr) is { } wrapped ? TryGetBareColumnReference(wrapped) : null;
    }

    private static ScalarExpression? TryGetWrappedColumnOperand(ScalarExpression expr) => expr switch
    {
        CastCall cast => cast.Parameter,
        ConvertCall convert => convert.Parameter,
        FunctionCall { CallTarget: null } func => SingleColumnArgument(func.Parameters),
        BinaryExpression bin => SingleColumnSide(bin),
        _ => null,
    };

    private static ScalarExpression? SingleColumnArgument(IList<ScalarExpression> parameters)
    {
        ScalarExpression? found = null;
        foreach (var parameter in parameters)
        {
            if (parameter is not ColumnReferenceExpression)
            {
                continue;
            }

            if (found is not null)
            {
                return null;
            }

            found = parameter;
        }

        return found;
    }

    private static ScalarExpression? SingleColumnSide(BinaryExpression bin)
    {
        var firstIsColumn = bin.FirstExpression is ColumnReferenceExpression;
        var secondIsColumn = bin.SecondExpression is ColumnReferenceExpression;
        if (firstIsColumn == secondIsColumn)
        {
            return null;
        }

        return firstIsColumn ? bin.FirstExpression : bin.SecondExpression;
    }

    private static string? TryGetStringLiteral(ScalarExpression expr) =>
        expr is StringLiteral lit ? lit.Value : null;

    private readonly record struct LiteralConstraint(
        ColumnKey Column, CmpOp Op, decimal? Numeric, string? Str, ScalarExpression Operand, ScalarExpression Literal,
        BooleanTernaryExpression? Between = null)
    {
        public bool IsInteger => IsIntegerSpelling(Literal);
    }

    private static LiteralConstraint? TryGetLiteralConstraint(BooleanComparisonExpression cmp)
    {
        var op = CmpOpHelper.ToCmpOp(cmp.ComparisonType);
        if (op is null)
        {
            return null;
        }

        var rightLiteral = TryGetLiteralValue(cmp.SecondExpression);
        if (TryGetColumnKey(cmp.FirstExpression) is { } column && HasLiteralValue(rightLiteral))
        {
            return new LiteralConstraint(
                column, op.Value, rightLiteral.Numeric, rightLiteral.Str, cmp.FirstExpression, cmp.SecondExpression);
        }

        var leftLiteral = TryGetLiteralValue(cmp.FirstExpression);
        if (TryGetColumnKey(cmp.SecondExpression) is { } column2 && HasLiteralValue(leftLiteral))
        {
            return new LiteralConstraint(
                column2, CmpOpHelper.Flip(op.Value), leftLiteral.Numeric, leftLiteral.Str, cmp.SecondExpression,
                cmp.FirstExpression);
        }

        return null;
    }

    private static (decimal? Numeric, string? Str) TryGetLiteralValue(ScalarExpression expr) =>

        expr is NullLiteral ? (null, null) : (TryGetNumericLiteral(expr), TryGetStringLiteral(expr));

    private static bool HasLiteralValue((decimal? Numeric, string? Str) value) => value.Numeric is not null || value.Str is not null;

    private static (bool Found, bool ColumnConfirmedNotNull) DetectContradiction(
        IReadOnlyList<BooleanExpression> conjuncts, Func<ColumnReferenceExpression, ColumnFacts> resolveColumnFacts)
    {
        foreach (var leaves in GroupByColumn(conjuncts).Select(group => group.Value))
        {
            var nullSeen = leaves.Any(c => c.IsNull);
            var notNullSeen = leaves.Any(c => c.IsNotNull);
            if (nullSeen && notNullSeen)
            {
                return (true, true);
            }

            if (DetectGroupContradiction(leaves, resolveColumnFacts) is { Found: true } contradiction)
            {
                return contradiction;
            }
        }

        return (false, false);
    }

    private static (bool Found, bool ColumnConfirmedNotNull) DetectGroupContradiction(
        IReadOnlyList<GroupedLeaf> leaves, Func<ColumnReferenceExpression, ColumnFacts> resolveColumnFacts)
    {
        var confirmedNotNull = IsColumnNotNull(leaves, resolveColumnFacts) == true;
        if (IsColumnLegacyLargeObject(leaves, resolveColumnFacts))
        {
            return (false, false);
        }

        var literalConstraints = leaves.Select(c => c.Constraint).Where(c => c is not null).Select(c => c!.Value).ToList();
        if (leaves.Any(c => c.IsNull) && literalConstraints.Count > 0)
        {
            return (true, confirmedNotNull);
        }

        if (NumbersCannotAllHold(leaves, literalConstraints, resolveColumnFacts))
        {
            return (true, confirmedNotNull);
        }

        var (required, excluded) = PartitionStringConstraints(literalConstraints, FactsOf(leaves, resolveColumnFacts).ValueType);
        var requiredValues = required.Select(literal => literal.Value).ToList();
        if (required.Overlaps(excluded)
            || RequiresAValueItsNotLikeRejects(leaves, resolveColumnFacts)
            || (requiredValues.Select(value => value.TrimEnd(' ')).Distinct(StringComparer.Ordinal).Skip(1).Any()
                && (ColumnGuaranteesDistinctLiterals(leaves, resolveColumnFacts) == true
                    || (ColumnGuaranteesDistinctAsciiLiterals(leaves, resolveColumnFacts) && requiredValues.TrueForAll(IsPrintableAscii)))))
        {
            return (true, confirmedNotNull);
        }

        return (false, false);
    }

    private static bool NumbersCannotAllHold(
        IReadOnlyList<GroupedLeaf> leaves, IReadOnlyList<LiteralConstraint> constraints,
        Func<ColumnReferenceExpression, ColumnFacts> resolveColumnFacts)
    {
        var type = FactsOf(leaves, resolveColumnFacts).ValueType;
        if (type is not null && ComparedValueRanges.Covers(type))
        {
            return ComparedValueRanges.CannotAllHold(
                [.. constraints
                    .Where(constraint => constraint.Numeric is not null)
                    .Select(constraint => new NumericConstraint(constraint.Op, constraint.Numeric!.Value, constraint.Literal))],
                type);
        }

        return TrustedNumericConstraints(leaves, constraints, resolveColumnFacts)
            .Aggregate(NumericValueRangeSet.Universal, (ranges, constraint) => ranges.Intersect(ToRangeSet(constraint.Op, constraint.Numeric!.Value)))
            .IsEmpty;
    }

    private static bool DetectTautology(
        IReadOnlyList<BooleanExpression> disjuncts, Func<ColumnReferenceExpression, ColumnFacts> resolveColumnFacts)
    {
        foreach (var leaves in GroupByColumn(disjuncts).Select(group => group.Value))
        {
            var nullSeen = leaves.Any(c => c.IsNull);
            var notNullSeen = leaves.Any(c => c.IsNotNull);
            if (nullSeen && notNullSeen)
            {

                return true;
            }

            if (IsGroupTautology(leaves, resolveColumnFacts))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsGroupTautology(IReadOnlyList<GroupedLeaf> leaves, Func<ColumnReferenceExpression, ColumnFacts> resolveColumnFacts)
    {
        if (IsColumnNotNull(leaves, resolveColumnFacts) != true || IsColumnLegacyLargeObject(leaves, resolveColumnFacts))
        {
            return false;
        }

        var literalConstraints = leaves.Select(c => c.Constraint).Where(c => c is not null).Select(c => c!.Value).ToList();
        var numericUnion = TrustedNumericConstraints(leaves, literalConstraints, resolveColumnFacts)
            .GroupBy(c => (TSqlFragment?)c.Between ?? c.Operand)
            .Where(member => member.Key is not BooleanTernaryExpression || member.Count() == 2)
            .Select(member => member.Aggregate(
                NumericValueRangeSet.Universal, (range, c) => range.Intersect(ToRangeSet(c.Op, c.Numeric!.Value))))
            .Aggregate((NumericValueRangeSet?)null, Union);
        if (numericUnion?.HasFullCoverage == true)
        {
            return true;
        }

        var (required, excluded) = PartitionStringConstraints(
            leaves.Where(c => c.Constraint is not null && !c.FromLike).Select(c => c.Constraint!.Value),
            FactsOf(leaves, resolveColumnFacts).ValueType);
        return required.Overlaps(excluded);
    }

    private static NumericValueRangeSet? Union(NumericValueRangeSet? current, NumericValueRangeSet next) => current is null ? next : current.Union(next);

    private static (HashSet<(string Value, bool National)> Required, HashSet<(string Value, bool National)> Excluded) PartitionStringConstraints(
        IEnumerable<LiteralConstraint> constraints, SqlType? valueType)
    {
        var required = new HashSet<(string Value, bool National)>();
        var excluded = new HashSet<(string Value, bool National)>();
        foreach (var constraint in constraints)
        {
            if (constraint.Literal is not StringLiteral literal || (!literal.IsNational && !literal.Value.All(char.IsAscii)))
            {
                continue;
            }

            var spelled = (literal.Value, literal.IsNational || valueType is { IsUnicodeString: true });
            if (constraint.Op == CmpOp.Eq)
            {
                required.Add(spelled);
            }
            else if (constraint.Op == CmpOp.Ne)
            {
                excluded.Add(spelled);
            }
        }

        return (required, excluded);
    }

    private readonly record struct GroupedLeaf(
        bool IsNull, bool IsNotNull, LiteralConstraint? Constraint, ColumnReferenceExpression ColumnRef, bool FromLike = false,
        string? NarrowEquality = null, string? NarrowNotLikePattern = null)
    {
        public ScalarExpression Operand => Constraint?.Operand ?? ColumnRef;
    }

    private static IReadOnlyList<LiteralConstraint> TrustedNumericConstraints(
        IReadOnlyList<GroupedLeaf> leaves, IReadOnlyList<LiteralConstraint> constraints,
        Func<ColumnReferenceExpression, ColumnFacts> resolveColumnFacts)
    {
        var numbers = constraints.Where(constraint => constraint.Numeric is not null).ToList();
        if (numbers.Count == 0)
        {
            return numbers;
        }

        var comparison = ComparedOperand.ComparisonOf(numbers[0].Operand, resolveColumnFacts);
        return comparison == NumericComparison.ApproximateColumn || FactsOf(leaves, resolveColumnFacts).IsApproximateNumeric
            ? []
            : ComparedOperand.TrustedNumbers(numbers, constraint => constraint.Numeric!.Value, constraint => constraint.IsInteger, comparison);
    }

    private static ColumnFacts FactsOf(
        IReadOnlyList<GroupedLeaf> leaves, Func<ColumnReferenceExpression, ColumnFacts> resolveColumnFacts) =>
        leaves.Count > 0 ? ComparedOperand.FactsOf(leaves[0].Operand, leaves[0].ColumnRef, resolveColumnFacts) : default;

    private static Dictionary<ColumnKey, List<GroupedLeaf>> GroupByColumn(IReadOnlyList<BooleanExpression> members)
    {
        var groups = new Dictionary<ColumnKey, List<GroupedLeaf>>();

        void Add(ColumnKey key, GroupedLeaf leaf)
        {
            if (!groups.TryGetValue(key, out var list))
            {
                groups[key] = list = [];
            }

            list.Add(leaf);
        }

        foreach (var member in members)
        {
            var unwrapped = member;
            while (unwrapped is BooleanParenthesisExpression paren)
            {
                unwrapped = paren.Expression;
            }

            switch (unwrapped)
            {
                case BooleanIsNullExpression { Expression: ColumnReferenceExpression colRef } isNull
                    when TryGetColumnKey(colRef) is { } key:
                    Add(key, new GroupedLeaf(!isNull.IsNot, isNull.IsNot, null, colRef));
                    break;

                case BooleanComparisonExpression cmp when TryGetLiteralConstraint(cmp) is { } constraint:
                    var colRef2 = TryGetBareColumnReference(cmp.FirstExpression) ?? TryGetBareColumnReference(cmp.SecondExpression);
                    if (colRef2 is not null)
                    {
                        Add(constraint.Column, new GroupedLeaf(
                            false, false, constraint, colRef2,
                            NarrowEquality: constraint.Op == CmpOp.Eq ? NarrowLiteralOf(cmp) : null));
                    }

                    break;

                case BooleanTernaryExpression { TernaryExpressionType: BooleanTernaryExpressionType.Between } between
                    when TryGetColumnKey(between.FirstExpression) is { } key
                        && between.FirstExpression is ColumnReferenceExpression colRef3
                        && TryGetNumericLiteral(between.SecondExpression) is { } lower
                        && TryGetNumericLiteral(between.ThirdExpression) is { } upper:
                    Add(key, new GroupedLeaf(false, false, new LiteralConstraint(
                        key, CmpOp.Ge, lower, null, colRef3, between.SecondExpression, between), colRef3));
                    Add(key, new GroupedLeaf(false, false, new LiteralConstraint(
                        key, CmpOp.Le, upper, null, colRef3, between.ThirdExpression, between), colRef3));
                    break;

                case LikePredicate like when LiteralLikeLeaf(like) is var (likeKey, likeLeaf):
                    Add(likeKey, likeLeaf);
                    break;
            }
        }

        return groups;
    }

    private static (ColumnKey Key, GroupedLeaf Leaf)? LiteralLikeLeaf(LikePredicate like)
    {
        if (like is not { EscapeExpression: null, FirstExpression: ColumnReferenceExpression column, SecondExpression: StringLiteral { Value: { } pattern } literal }
            || TryGetColumnKey(column) is not { } key
            || HasLikeWildcard(pattern))
        {
            return null;
        }

        if (!like.NotDefined)
        {
            return (key, new GroupedLeaf(false, false, new LiteralConstraint(key, CmpOp.Eq, null, pattern, column, literal), column, FromLike: true));
        }

        return literal.IsNational ? null : (key, new GroupedLeaf(false, false, null, column, NarrowNotLikePattern: pattern));
    }

    private static string? NarrowLiteralOf(BooleanComparisonExpression cmp) =>
        (cmp.SecondExpression as StringLiteral ?? cmp.FirstExpression as StringLiteral) is { IsNational: false } literal ? literal.Value : null;

    private static bool RequiresAValueItsNotLikeRejects(
        IReadOnlyList<GroupedLeaf> leaves, Func<ColumnReferenceExpression, ColumnFacts> resolveColumnFacts) =>
        leaves.Any(rejection => rejection.NarrowNotLikePattern is { } pattern
            && IsPrintableAscii(pattern)
            && !pattern.EndsWith(' ')
            && leaves.Any(leaf => string.Equals(leaf.NarrowEquality, pattern, StringComparison.Ordinal))
            && resolveColumnFacts(rejection.ColumnRef).LikeAgreesWithAsciiEquality);

    private static bool HasLikeWildcard(string pattern) => pattern.AsSpan().IndexOfAny("%_[]") >= 0;

    private static bool IsPrintableAscii(string value) => value.All(character => character is >= ' ' and <= '~');

    private static bool ColumnGuaranteesDistinctAsciiLiterals(
        IReadOnlyList<GroupedLeaf> leaves, Func<ColumnReferenceExpression, ColumnFacts> resolveColumnFacts) =>
        FactsOf(leaves, resolveColumnFacts).CollationGuaranteesDistinctAsciiLiterals;

    private static bool? IsColumnNotNull(
        IReadOnlyList<GroupedLeaf> leaves, Func<ColumnReferenceExpression, ColumnFacts> resolveColumnFacts) =>
        FactsOf(leaves, resolveColumnFacts).IsNotNull;

    private static bool IsColumnLegacyLargeObject(
        IReadOnlyList<GroupedLeaf> leaves, Func<ColumnReferenceExpression, ColumnFacts> resolveColumnFacts) =>
        FactsOf(leaves, resolveColumnFacts).IsLegacyLargeObject;

    private static bool? ColumnGuaranteesDistinctLiterals(
        IReadOnlyList<GroupedLeaf> leaves, Func<ColumnReferenceExpression, ColumnFacts> resolveColumnFacts) =>
        FactsOf(leaves, resolveColumnFacts).CollationGuaranteesDistinctLiterals;
}
