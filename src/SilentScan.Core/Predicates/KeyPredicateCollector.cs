using System.Globalization;
using Microsoft.SqlServer.TransactSql.ScriptDom;
using SilentScan.Core.Catalog;
using SilentScan.Core.Lineage;
using SilentScan.Core.TypeInference;

namespace SilentScan.Core.Predicates;

internal sealed class KeyPredicateCollector(
    ConstrainedStatement statement,
    string sourcePath,
    DatabaseCatalog catalog,
    IReadOnlyDictionary<string, SqlType?> variableTypes,
    bool recompiles)
{
    private enum Part
    {
        Equality,
        Points,
        Lower,
        Upper,
        Both,
    }

    private sealed record Operand(SqlType Type, bool IsVariable, string ExactKey, string LooseKey);

    private sealed record Classified(ColumnProvenance.BaseColumn Column, Part Part, int PointCount, IReadOnlyList<Operand> Operands);

    private sealed class Tally
    {
        public int Equalities { get; set; }

        public int Lists { get; set; }

        public int Lowers { get; set; }

        public int Uppers { get; set; }

        public int PointCount { get; set; }

        public bool Unclassified { get; set; }
    }

    public IReadOnlyDictionary<(string Table, string Column), KeyColumnPredicate> Collect()
    {
        var comparer = TableColumnKeyComparer.For(catalog);
        var tallies = new Dictionary<(string Table, string Column), Tally>(comparer);

        foreach (var conjunct in PredicateTreeWalker.FlattenAnd(statement.WhereCondition))
        {
            Absorb(tallies, conjunct);
        }

        foreach (var join in statement.JoinNodes)
        {
            foreach (var conjunct in PredicateTreeWalker.FlattenAnd(join.SearchCondition))
            {
                if (join.QualifiedJoinType == QualifiedJoinType.Inner)
                {
                    Absorb(tallies, conjunct);
                }
                else
                {
                    MarkReferencedColumns(tallies, conjunct);
                }
            }
        }

        return tallies.ToDictionary(pair => pair.Key, pair => Resolve(pair.Value), comparer);
    }

    private void Absorb(Dictionary<(string Table, string Column), Tally> tallies, BooleanExpression conjunct)
    {
        if (Classify(conjunct) is not { } classified)
        {
            MarkReferencedColumns(tallies, conjunct);
            return;
        }

        var tally = TallyOf(tallies, classified.Column.TableQualifiedName, classified.Column.ColumnName);
        switch (classified.Part)
        {
            case Part.Equality:
                tally.Equalities++;
                break;
            case Part.Points:
                tally.Lists++;
                tally.PointCount = classified.PointCount;
                break;
            case Part.Lower:
                tally.Lowers++;
                break;
            case Part.Upper:
                tally.Uppers++;
                break;
            default:
                tally.Lowers++;
                tally.Uppers++;
                break;
        }
    }

    private void MarkReferencedColumns(Dictionary<(string Table, string Column), Tally> tallies, BooleanExpression conjunct)
    {
        var referenced = new HashSet<(string Table, string Column)>(TableColumnKeyComparer.For(catalog));
        conjunct.Accept(new BaseColumnResolver.ColumnReferenceCollector(sourcePath, statement.ScopeChain, referenced, catalog));
        foreach (var (table, column) in referenced)
        {
            TallyOf(tallies, table, column).Unclassified = true;
        }
    }

    private static Tally TallyOf(Dictionary<(string Table, string Column), Tally> tallies, string table, string column)
    {
        if (!tallies.TryGetValue((table, column), out var tally))
        {
            tally = new Tally();
            tallies[(table, column)] = tally;
        }

        return tally;
    }

    private static KeyColumnPredicate Resolve(Tally tally)
    {
        var bounds = tally.Lowers + tally.Uppers;
        return tally switch
        {
            { Unclassified: true } => new KeyColumnPredicate(KeyPredicateClass.Unclassified, 0),
            { Equalities: 1, Lists: 0 } when bounds == 0 => new KeyColumnPredicate(KeyPredicateClass.Equality, 1),
            { Lists: 1, Equalities: 0 } when bounds == 0 => new KeyColumnPredicate(KeyPredicateClass.Points, tally.PointCount),
            { Equalities: 0, Lists: 0, Lowers: <= 1, Uppers: <= 1 } when bounds > 0 => new KeyColumnPredicate(KeyPredicateClass.Range, 0),
            _ => new KeyColumnPredicate(KeyPredicateClass.Unclassified, 0),
        };
    }

    private Classified? Classify(BooleanExpression conjunct) => conjunct switch
    {
        BooleanComparisonExpression comparison => ClassifyComparison(comparison),
        InPredicate { NotDefined: false, Subquery: null } list => ClassifyList(list),
        BooleanTernaryExpression { TernaryExpressionType: BooleanTernaryExpressionType.Between } between => ClassifyBetween(between),
        BooleanIsNullExpression { Expression: ColumnReferenceExpression } isNull => ClassifyIsNull(isNull),
        LikePredicate { NotDefined: false, EscapeExpression: null, FirstExpression: ColumnReferenceExpression } like => ClassifyLike(like),
        BooleanBinaryExpression { BinaryExpressionType: BooleanBinaryExpressionType.Or } disjunction => ClassifyDisjunction(disjunction),
        _ => null,
    };

    private Classified? ClassifyComparison(BooleanComparisonExpression comparison)
    {
        var columnFirst = comparison.FirstExpression is ColumnReferenceExpression;
        var columnSide = columnFirst ? comparison.FirstExpression : comparison.SecondExpression;
        var otherSide = columnFirst ? comparison.SecondExpression : comparison.FirstExpression;
        var comparisonType = columnFirst ? comparison.ComparisonType : Mirrored(comparison.ComparisonType);

        var part = comparisonType switch
        {
            BooleanComparisonType.Equals => (Part?)Part.Equality,
            BooleanComparisonType.LessThan or BooleanComparisonType.LessThanOrEqualTo => Part.Upper,
            BooleanComparisonType.GreaterThan or BooleanComparisonType.GreaterThanOrEqualTo => Part.Lower,
            _ => null,
        };

        return part is { } resolvedPart && Bind(columnSide, [otherSide]) is { } bound
            ? new Classified(bound.Column, resolvedPart, 1, bound.Operands)
            : null;
    }

    private Classified? ClassifyList(InPredicate list)
    {
        if (Bind(list.Expression, list.Values) is not { } bound || PointCount(bound.Operands) is not { } count)
        {
            return null;
        }

        return new Classified(bound.Column, PointsPart(count), count, bound.Operands);
    }

    private static Part PointsPart(int count) => count == 1 ? Part.Equality : Part.Points;

    private Classified? ClassifyBetween(BooleanTernaryExpression between) =>
        Bind(between.FirstExpression, [between.SecondExpression, between.ThirdExpression]) is { } bound
            ? new Classified(bound.Column, Part.Both, 2, bound.Operands)
            : null;

    private Classified? ClassifyIsNull(BooleanIsNullExpression isNull)
    {
        if (BaseColumnResolver.ResolveBaseColumn(isNull.Expression, sourcePath, statement.ScopeChain, catalog) is not { IsNullableSide: false } column
            || catalog.Find(column.TableQualifiedName)?.FindColumn(column.ColumnName, catalog.IdentifierComparer) is not { IsNullable: true, IsComputed: false }
            || CheckConstraintNullability.IsEffectivelyNotNull(catalog, column.TableQualifiedName, column.ColumnName))
        {
            return null;
        }

        return new Classified(column, isNull.IsNot ? Part.Both : Part.Equality, 1, []);
    }

    private Classified? ClassifyLike(LikePredicate like)
    {
        var hasRange = like.SecondExpression switch
        {
            StringLiteral literal => LikeHasRange(literal.Value),
            VariableReference => !recompiles,
            _ => false,
        };

        return hasRange
            && Bind(like.FirstExpression, [like.SecondExpression]) is { Column.Type.Category: SqlTypeCategory.Char or SqlTypeCategory.VarChar or SqlTypeCategory.NChar or SqlTypeCategory.NVarChar } bound
                ? new Classified(bound.Column, Part.Both, 1, bound.Operands)
                : null;
    }

    private static bool LikeHasRange(string pattern) => pattern.Length > 0 && char.IsAsciiLetterOrDigit(pattern[0]);

    private Classified? ClassifyDisjunction(BooleanBinaryExpression disjunction)
    {
        var disjuncts = Disjuncts(disjunction).ToList();
        if (ClassifyNullSafeEquality(disjuncts) is { } nullSafe)
        {
            return nullSafe;
        }

        var equalities = disjuncts.Select(d => d is BooleanComparisonExpression c ? ClassifyComparison(c) : null).ToList();
        if (equalities.Any(e => e is not { Part: Part.Equality })
            || equalities.Select(e => e!.Column).Distinct(TableColumnKeyComparer.For(catalog)).Count() != 1)
        {
            return null;
        }

        var operands = equalities.SelectMany(e => e!.Operands).ToList();
        return PointCount(operands) is { } count
            ? new Classified(equalities[0]!.Column, PointsPart(count), count, operands)
            : null;
    }

    private Classified? ClassifyNullSafeEquality(List<BooleanExpression> disjuncts)
    {
        if (disjuncts.Count != 2)
        {
            return null;
        }

        var comparison = disjuncts.OfType<BooleanComparisonExpression>().FirstOrDefault(c => c.ComparisonType == BooleanComparisonType.Equals);
        var nullTests = disjuncts.OfType<BooleanBinaryExpression>().FirstOrDefault(b => b.BinaryExpressionType == BooleanBinaryExpressionType.And);
        if (comparison is not { FirstExpression: ColumnReferenceExpression column, SecondExpression: VariableReference variable }
            || nullTests is not
            {
                FirstExpression: BooleanIsNullExpression { IsNot: false } first,
                SecondExpression: BooleanIsNullExpression { IsNot: false } second,
            }
            || !new[] { first, second }.Any(test => test.Expression is VariableReference tested && tested.Name.Equals(variable.Name, StringComparison.OrdinalIgnoreCase))
            || !new[] { first, second }.Any(test => test.Expression is ColumnReferenceExpression tested && SameColumn(tested, column)))
        {
            return null;
        }

        return ClassifyComparison(comparison);
    }

    private bool SameColumn(ColumnReferenceExpression left, ColumnReferenceExpression right) =>
        BaseColumnResolver.ResolveBaseColumn(left, sourcePath, statement.ScopeChain, catalog) is { } first
        && BaseColumnResolver.ResolveBaseColumn(right, sourcePath, statement.ScopeChain, catalog) is { } second
        && first.TableQualifiedName == second.TableQualifiedName
        && catalog.IdentifierComparer.Equals(first.ColumnName, second.ColumnName);

    private static IEnumerable<BooleanExpression> Disjuncts(BooleanExpression expression)
    {
        switch (expression)
        {
            case BooleanParenthesisExpression parenthesis:
                foreach (var inner in Disjuncts(parenthesis.Expression))
                {
                    yield return inner;
                }

                break;
            case BooleanBinaryExpression { BinaryExpressionType: BooleanBinaryExpressionType.Or } or:
                foreach (var inner in Disjuncts(or.FirstExpression).Concat(Disjuncts(or.SecondExpression)))
                {
                    yield return inner;
                }

                break;
            default:
                yield return expression;
                break;
        }
    }

    private static BooleanComparisonType Mirrored(BooleanComparisonType type) => type switch
    {
        BooleanComparisonType.LessThan => BooleanComparisonType.GreaterThan,
        BooleanComparisonType.LessThanOrEqualTo => BooleanComparisonType.GreaterThanOrEqualTo,
        BooleanComparisonType.GreaterThan => BooleanComparisonType.LessThan,
        BooleanComparisonType.GreaterThanOrEqualTo => BooleanComparisonType.LessThanOrEqualTo,
        _ => type,
    };

    private (ColumnProvenance.BaseColumn Column, IReadOnlyList<Operand> Operands)? Bind(ScalarExpression columnSide, IEnumerable<ScalarExpression> values)
    {
        if (BaseColumnResolver.ResolveBaseColumn(columnSide, sourcePath, statement.ScopeChain, catalog) is not { } column)
        {
            return null;
        }

        var operands = new List<Operand>();
        foreach (var value in values)
        {
            if (OperandOf(value) is not { } operand || !KeyOperandTypeRules.KeepsColumnUnconverted(column.Type, operand.Type))
            {
                return null;
            }

            operands.Add(operand);
        }

        return (column, operands);
    }

    private int? PointCount(IReadOnlyList<Operand> operands)
    {
        if (operands.Any(o => o.IsVariable))
        {
            return recompiles ? null : operands.Count;
        }

        var exact = operands.Select(o => o.ExactKey).Distinct(StringComparer.Ordinal).Count();
        var loose = operands.Select(o => o.LooseKey).Distinct(StringComparer.Ordinal).Count();
        return exact == loose ? exact : null;
    }

    private Operand? OperandOf(ScalarExpression expression)
    {
        switch (expression)
        {
            case ParenthesisExpression parenthesis:
                return OperandOf(parenthesis.Expression);
            case VariableReference variable when variableTypes.GetValueOrDefault(variable.Name) is { } variableType:
                return new Operand(variableType, true, variable.Name, variable.Name);
            case UnaryExpression { UnaryExpressionType: UnaryExpressionType.Negative, Expression: Literal negated } when IsNumeric(negated):
                return LiteralOperand(negated, "-");
            case Literal literal when literal is not NullLiteral:
                return LiteralOperand(literal, string.Empty);
            default:
                return null;
        }
    }

    private static bool IsNumeric(Literal literal) => literal is IntegerLiteral or NumericLiteral or RealLiteral or MoneyLiteral;

    private static Operand? LiteralOperand(Literal literal, string sign)
    {
        if (LiteralTypeResolver.Resolve(literal) is not { } type)
        {
            return null;
        }

        var exact = sign + literal.Value;
        var loose = IsNumeric(literal) && decimal.TryParse(exact, NumberStyles.Float, CultureInfo.InvariantCulture, out var number)
            ? number.ToString(CultureInfo.InvariantCulture)
            : exact.TrimEnd(' ').ToUpperInvariant();
        return new Operand(type, false, exact, loose);
    }
}
