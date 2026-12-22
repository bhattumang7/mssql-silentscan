using Microsoft.SqlServer.TransactSql.ScriptDom;
using SilentScan.Core.Catalog;
using SilentScan.Core.Optimizer.Algebrizer;
using SilentScan.Core.Optimizer.Cardinality;
using SilentScan.Core.Parsing;

namespace SilentScan.Core.Optimizer.Ir;

public sealed record ConstComparison(ScalarOp Expr, int Mask);

public sealed partial class ConstraintProperty
{
    private const int LessMask = 1;

    private const int EqualMask = 2;

    private const int GreaterMask = 4;

    private const int NullSafeEqualMask = 0x42;

    private const int NullSafeNotEqualMask = 0x25;

    private static readonly IReadOnlyDictionary<ColRefId, IReadOnlyList<ConstComparison>> NoComparisons =
        new Dictionary<ColRefId, IReadOnlyList<ConstComparison>>();

    public static readonly ConstraintProperty Empty = new([], NoComparisons, ColRefSet.Empty, ColRefSet.Empty, false);

    public static readonly ConstraintProperty Contradiction = new([], NoComparisons, ColRefSet.Empty, ColRefSet.Empty, true);

    private readonly Dictionary<ColRefId, ConstraintDomain> _domains;

    private readonly IReadOnlyDictionary<ColRefId, IReadOnlyList<ConstComparison>> _comparisons;

    private readonly ColRefSet _notNullColumns;

    private readonly ColRefSet _constantColumns;

    private ConstraintProperty(
        Dictionary<ColRefId, ConstraintDomain> domains,
        IReadOnlyDictionary<ColRefId, IReadOnlyList<ConstComparison>> comparisons,
        ColRefSet notNullColumns,
        ColRefSet constantColumns,
        bool isContradiction)
    {
        _domains = domains;
        _comparisons = comparisons;
        _notNullColumns = notNullColumns;
        _constantColumns = constantColumns;
        IsContradiction = isContradiction;
    }

    public bool IsContradiction { get; }

    public IReadOnlyDictionary<ColRefId, ConstraintDomain> Domains => _domains;

    public IReadOnlyDictionary<ColRefId, IReadOnlyList<ConstComparison>> Comparisons => _comparisons;

    public ConstraintProperty AndComparison(ColRefId colRef, ScalarOp expr, int mask)
    {
        if (IsContradiction)
        {
            return Contradiction;
        }

        var next = new Dictionary<ColRefId, IReadOnlyList<ConstComparison>>(_comparisons);
        var list = next.TryGetValue(colRef, out var current) ? new List<ConstComparison>(current) : [];
        var index = list.FindIndex(c => c.Expr.Equals(expr));
        if (index < 0)
        {
            list.Add(new ConstComparison(expr, mask));
        }
        else
        {
            var narrowed = list[index].Mask & mask;
            if (narrowed == 0)
            {
                return Contradiction;
            }

            list[index] = list[index] with { Mask = narrowed };
        }

        next[colRef] = list;
        return new ConstraintProperty(_domains, next, _notNullColumns, _constantColumns, false);
    }

    public ConstraintProperty AndNotNullColumns(ColRefSet columns)
    {
        if (IsContradiction || columns.IsSubsetOf(_notNullColumns))
        {
            return this;
        }

        if (columns.ToList().Any(column => _domains.TryGetValue(column, out var domain) && domain.Intervals.Count == 0))
        {
            return Contradiction;
        }

        return new ConstraintProperty(_domains, _comparisons, _notNullColumns.Union(columns), _constantColumns, false);
    }

    public ConstraintProperty AndConstantColumns(ColRefSet columns) =>
        IsContradiction || columns.IsSubsetOf(_constantColumns)
            ? this
            : new ConstraintProperty(_domains, _comparisons, _notNullColumns, _constantColumns.Union(columns), false);

    public ConstraintDomain GetDomain(ColRefId colRef)
    {
        if (IsContradiction)
        {
            return ConstraintDomain.Contradiction;
        }

        var domain = _domains.TryGetValue(colRef, out var dom) ? dom : ConstraintDomain.Unconstrained;
        return _notNullColumns.Contains(colRef) ? domain.Intersect(ConstraintDomain.NotNull) : domain;
    }

    public ConstraintProperty Constrain(ColRefId colRef, ConstraintDomain domain)
    {
        if (IsContradiction || domain.IsContradiction)
        {
            return Contradiction;
        }

        var next = new Dictionary<ColRefId, ConstraintDomain>(_domains);
        var existing = next.TryGetValue(colRef, out var cur) ? cur : ConstraintDomain.Unconstrained;
        var intersected = existing.Intersect(domain);
        if (intersected.IsContradiction || (intersected.Intervals.Count == 0 && _notNullColumns.Contains(colRef)))
        {
            return Contradiction;
        }

        if (!intersected.IsUninformative)
        {
            next[colRef] = intersected;
        }

        return new ConstraintProperty(next, _comparisons, _notNullColumns, _constantColumns, false);
    }

    public ConstraintProperty Intersect(ConstraintProperty other)
    {
        ArgumentNullException.ThrowIfNull(other);

        if (IsContradiction || other.IsContradiction)
        {
            return Contradiction;
        }

        var result = this;
        foreach (var (col, dom) in other._domains)
        {
            result = result.Constrain(col, dom);
            if (result.IsContradiction)
            {
                return Contradiction;
            }
        }

        foreach (var (col, comparisons) in other._comparisons)
        {
            foreach (var comparison in comparisons)
            {
                result = result.AndComparison(col, comparison.Expr, comparison.Mask);
                if (result.IsContradiction)
                {
                    return Contradiction;
                }
            }
        }

        return result.AndNotNullColumns(other._notNullColumns).AndConstantColumns(other._constantColumns);
    }

    public ConstraintProperty Union(ConstraintProperty other)
    {
        ArgumentNullException.ThrowIfNull(other);

        if (IsContradiction)
        {
            return other;
        }

        if (other.IsContradiction)
        {
            return this;
        }

        var result = new Dictionary<ColRefId, ConstraintDomain>();
        foreach (var (col, domA) in _domains)
        {
            if (other._domains.TryGetValue(col, out var domB))
            {
                var u = domA.Union(domB);
                if (!u.IsUninformative)
                {
                    result[col] = u;
                }
            }
        }

        var notNull = ColRefSet.From(_notNullColumns.Union(other._notNullColumns).ToList()
            .Where(column => !GetDomain(column).AllowsNull && !other.GetDomain(column).AllowsNull));
        return new ConstraintProperty(result, NoComparisons, notNull, ColRefSet.Empty, false);
    }

    public ConstraintProperty Remap(IReadOnlyList<ColRefId> childColumns, IReadOnlyList<ColRefId> parentColumns)
    {
        ArgumentNullException.ThrowIfNull(childColumns);
        ArgumentNullException.ThrowIfNull(parentColumns);

        if (IsContradiction)
        {
            return this;
        }

        var equivalences = ColRefEquivalenceClasses.Empty.AddParentEquivalences(childColumns, parentColumns);
        var result = Empty;
        for (var i = 0; i < childColumns.Count; i++)
        {
            if (_domains.TryGetValue(childColumns[i], out var domain))
            {
                result = result.Constrain(parentColumns[i], domain);
            }

            result = result.CopyComparisonsFrom(this, childColumns[i], parentColumns[i]);
            if (_notNullColumns.Contains(childColumns[i]))
            {
                result = result.AndNotNullColumns(ColRefSet.Singleton(parentColumns[i]));
            }

            if (_constantColumns.Contains(childColumns[i]))
            {
                result = result.AndConstantColumns(ColRefSet.Singleton(parentColumns[i]));
            }
        }

        return equivalences.Classes.Count == 0 ? result : result.PropagateEquivalences(equivalences);
    }

    public ConstraintProperty CopyComparisonsFrom(ConstraintProperty source, ColRefId sourceCol, ColRefId targetCol)
    {
        ArgumentNullException.ThrowIfNull(source);

        if (IsContradiction || !source._comparisons.TryGetValue(sourceCol, out var comparisons))
        {
            return this;
        }

        var result = this;
        foreach (var comparison in comparisons)
        {
            result = result.AndComparison(targetCol, comparison.Expr, comparison.Mask);
        }

        return result;
    }

    public bool Implies(ConstraintProperty target)
    {
        ArgumentNullException.ThrowIfNull(target);

        if (IsContradiction)
        {
            return true;
        }

        if (target.IsContradiction)
        {
            return false;
        }

        foreach (var (col, targetDom) in target._domains)
        {
            var sourceDom = GetDomain(col);
            if (!sourceDom.Implies(targetDom))
            {
                return false;
            }
        }

        foreach (var (col, targetComparisons) in target._comparisons)
        {
            foreach (var targetComparison in targetComparisons)
            {
                var implied = _comparisons.TryGetValue(col, out var sourceComparisons)
                    && sourceComparisons.Any(s => s.Expr.Equals(targetComparison.Expr) && (s.Mask & ~targetComparison.Mask) == 0);
                if (!implied)
                {
                    return false;
                }
            }
        }

        return true;
    }

    public static ConstraintProperty ExtractFromScalar(
        ScalarOp pred,
        ColRefEquivalenceClasses? equivalences = null,
        ColRefTable? colRefs = null)
    {
        ArgumentNullException.ThrowIfNull(pred);

        var bound = LiteralBindingScope.Current == LiteralBinding.SimpleParameterized ? LiteralParameterizer.Apply(pred) : pred;
        var rejected = ColRefSet.From(bound.UsedColRefs().ToList().Where(bound.IsNullRejecting));
        return ExtractFromBoundScalar(bound, equivalences, colRefs, rejected);
    }

    private static ConstraintProperty ExtractFromBoundScalar(
        ScalarOp pred,
        ColRefEquivalenceClasses? equivalences,
        ColRefTable? colRefs,
        ColRefSet notNullColumns)
    {
        var mergedEq = CollectEquivalences(pred, equivalences ?? ColRefEquivalenceClasses.Empty);
        return ExtractCore(pred, colRefs, mergedEq)
            .AndNotNullColumns(notNullColumns)
            .PropagateEquivalences(mergedEq, colRefs);
    }

    public ConstraintProperty PropagateEquivalences(ColRefEquivalenceClasses? equivalences, ColRefTable? colRefs = null)
    {
        if (IsContradiction)
        {
            return this;
        }

        var classes = equivalences ?? ColRefEquivalenceClasses.Empty;
        var prop = this;
        while (true)
        {
            var induced = prop.AddConstantEqualityClasses(prop.AddConstantSetClasses(classes, colRefs));
            var next = prop.ApplyEquivalenceClasses(induced);
            if (next.IsContradiction)
            {
                return Contradiction;
            }

            if (ClassShape(induced) == ClassShape(classes))
            {
                return next;
            }

            classes = induced;
            prop = next;
        }
    }

    private static (int Classes, int Members) ClassShape(ColRefEquivalenceClasses classes) =>
        (classes.Classes.Count, classes.Classes.Sum(c => c.ToList().Count));

    private ColRefEquivalenceClasses AddConstantEqualityClasses(ColRefEquivalenceClasses classes)
    {
        var byExpr = new Dictionary<(ScalarOp Expr, int Mask), List<ColRefId>>();
        foreach (var (col, comparisons) in _comparisons)
        {
            foreach (var comparison in comparisons.Where(c => IsEqualityMask(c.Mask)))
            {
                if (!byExpr.TryGetValue((comparison.Expr, comparison.Mask), out var members))
                {
                    byExpr[(comparison.Expr, comparison.Mask)] = members = [];
                }

                members.Add(col);
            }
        }

        var induced = classes;
        foreach (var members in byExpr.Values)
        {
            for (var i = 1; i < members.Count; i++)
            {
                induced = induced.AddEquality(members[0], members[i]);
            }
        }

        return induced;
    }

    private ConstraintProperty ApplyEquivalenceClasses(ColRefEquivalenceClasses equivalences)
    {
        var prop = this;
        foreach (var eqClass in equivalences.Classes)
        {
            var members = eqClass.ToList();
            if (members.Count < 2)
            {
                continue;
            }

            if (members.Any(prop._notNullColumns.Contains))
            {
                prop = prop.AndNotNullColumns(eqClass);
                if (prop.IsContradiction)
                {
                    return Contradiction;
                }
            }

            var combined = ConstraintDomain.Unconstrained;
            foreach (var m in members)
            {
                if (prop._domains.TryGetValue(m, out var own))
                {
                    combined = combined.Intersect(own);
                }
            }

            foreach (var m in members)
            {
                prop = prop.Constrain(m, combined);
                if (prop.IsContradiction)
                {
                    return Contradiction;
                }
            }

            var shared = members
                .SelectMany(m => prop._comparisons.TryGetValue(m, out var comparisons) ? comparisons : [])
                .ToList();
            foreach (var m in members)
            {
                foreach (var comparison in shared)
                {
                    prop = prop.AndComparison(m, comparison.Expr, comparison.Mask);
                    if (prop.IsContradiction)
                    {
                        return Contradiction;
                    }
                }
            }
        }

        return prop;
    }

    private static ColRefEquivalenceClasses CollectEquivalences(ScalarOp pred, ColRefEquivalenceClasses eq)
    {
        switch (pred)
        {
            case ScaLogical { Operator: LogicalBoolOp.And } andOp:
                foreach (var child in andOp.Children)
                {
                    eq = CollectEquivalences(child, eq);
                }

                return eq;

            case ScaComp { Operator: ComparisonOperator.Equal, Left: ScaColRef l, Right: ScaColRef r }
                when l.ColRef != r.ColRef:
                return eq.AddEquality(l.ColRef, r.ColRef);

            default:
                return eq;
        }
    }

    public static ConstraintProperty ExtractFromTableConstraints(
        DatabaseCatalog catalog,
        CatalogTable table,
        IReadOnlyList<ColumnBinding> bindings,
        ColRefTable colRefs)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        ArgumentNullException.ThrowIfNull(table);
        ArgumentNullException.ThrowIfNull(bindings);
        ArgumentNullException.ThrowIfNull(colRefs);

        var result = Empty;
        var colMap = new Dictionary<string, ColRefId>(StringComparer.OrdinalIgnoreCase);
        foreach (var b in bindings)
        {
            colMap[b.ColumnName] = b.ColRef;
            var meta = colRefs.Get(b.ColRef);
            if (!meta.IsNullable)
            {
                result = result.AndNotNullable(b.ColRef);
            }
        }

        foreach (var check in catalog.CheckConstraints)
        {
            if (check.IsDisabled || check.IsNotTrusted || check.IsNotForReplication)
            {
                continue;
            }

            if (!string.Equals(check.TableQualifiedName, table.QualifiedName, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (string.IsNullOrWhiteSpace(check.DefinitionText))
            {
                continue;
            }

            var parsed = SqlScriptParser.ParseCatalogText(catalog, check.ConstraintName, $"SELECT 1 WHERE {check.DefinitionText};");
            if (parsed.HasErrors
                || parsed.Fragment is not TSqlScript { Batches: [{ Statements: [SelectStatement { QueryExpression: QuerySpecification { WhereClause.SearchCondition: { } boolExpr } }] }] })
            {
                continue;
            }

            var boundScalar = SqlAlgebrizer.BindStandaloneFilter(boolExpr, colMap, colRefs);
            var checkProp = ExtractFromBoundScalar(boundScalar, null, colRefs, ColRefSet.Empty);
            foreach (var col in checkProp.Domains.Keys)
            {
                if (colRefs.Get(col).IsNullable && !ExplicitlyForbidsNull(boundScalar, col))
                {
                    checkProp = new ConstraintProperty(
                        checkProp.Domains.ToDictionary(
                            kv => kv.Key,
                            kv => kv.Key == col ? kv.Value.Union(ConstraintDomain.NullOnly) : kv.Value),
                        checkProp._comparisons,
                        checkProp._notNullColumns,
                        checkProp._constantColumns,
                        checkProp.IsContradiction);
                }
            }

            result = result.Intersect(checkProp);
        }

        return result;
    }

    private static bool ExplicitlyForbidsNull(ScalarOp pred, ColRefId col) => pred switch
    {
        ScaIsNull { IsNotNull: true, Child: ScaColRef c } => c.ColRef == col,
        ScaLogical { Operator: LogicalBoolOp.Not, Children: [ScaIsNull { IsNotNull: false, Child: ScaColRef c }] } => c.ColRef == col,
        ScaLogical { Operator: LogicalBoolOp.Not, Children: [ScaComp { Operator: ComparisonOperator.Equal, IsNullSafe: true } cmp] } =>
            (cmp.Left is ScaColRef lc && lc.ColRef == col && cmp.Right is ScaConst { IsNull: true })
            || (cmp.Right is ScaColRef rc && rc.ColRef == col && cmp.Left is ScaConst { IsNull: true }),
        ScaLogical { Operator: LogicalBoolOp.Not, Children: [ScaLogical { Operator: LogicalBoolOp.Not, Children: [var doubleInner] }] } =>
            ExplicitlyForbidsNull(doubleInner, col),
        ScaLogical { Operator: LogicalBoolOp.And } andOp => andOp.Children.Any(c => ExplicitlyForbidsNull(c, col)),
        _ => false,
    };

    public static ConstraintProperty ExtractFromFilterDefinition(
        string? filterDefinition,
        IReadOnlyList<ColumnBinding> bindings,
        ColRefTable colRefs)
    {
        if (string.IsNullOrWhiteSpace(filterDefinition))
        {
            return Empty;
        }

        var parsed = SqlScriptParser.ParseText("filter", $"SELECT 1 WHERE {filterDefinition};");
        if (parsed.HasErrors
            || parsed.Fragment is not TSqlScript { Batches: [{ Statements: [SelectStatement { QueryExpression: QuerySpecification { WhereClause.SearchCondition: { } boolExpr } }] }] })
        {
            return Empty;
        }

        var colMap = new Dictionary<string, ColRefId>(StringComparer.OrdinalIgnoreCase);
        foreach (var b in bindings)
        {
            colMap[b.ColumnName] = b.ColRef;
        }

        var boundScalar = SqlAlgebrizer.BindStandaloneFilter(boolExpr, colMap, colRefs);
        return ExtractFromScalar(boundScalar, colRefs: colRefs);
    }

    private static bool SpansClasses(ScalarOp pred, ColRefEquivalenceClasses classes)
    {
        var columns = pred.UsedColRefs().ToList();
        return columns.Count > 1 && columns.Any(column => !classes.AreEquivalent(columns[0], column));
    }

    private static ConstraintProperty ExtractCore(ScalarOp pred, ColRefTable? colRefs, ColRefEquivalenceClasses classes)
    {
        switch (pred)
        {
            case ScaConst { IsNull: false, Value: bool b }:
                return b ? Empty : Contradiction;

            case ScaConst { IsNull: true }:
                return Contradiction;

            case ScaLogical { Operator: LogicalBoolOp.And } andOp:
            {
                var acc = Empty;
                var conjuncts = new List<ScalarOp>();
                PredicateConjuncts.CollectConstraintConjuncts(andOp, conjuncts);
                foreach (var child in conjuncts)
                {
                    acc = acc.Intersect(ExtractCore(child, colRefs, classes));
                    if (acc.IsContradiction)
                    {
                        return Contradiction;
                    }
                }

                return acc;
            }

            case ScaLogical { Operator: LogicalBoolOp.Or or LogicalBoolOp.Not } when SpansClasses(pred, classes):
                return Empty;

            case ScaLogical { Operator: LogicalBoolOp.Or } orOp:
            {
                if (orOp.Children.Count == 0)
                {
                    return Empty;
                }

                var acc = ExtractCore(orOp.Children[0], colRefs, classes).PropagateEquivalences(classes, colRefs);
                for (var i = 1; i < orOp.Children.Count; i++)
                {
                    acc = acc.Union(ExtractCore(orOp.Children[i], colRefs, classes).PropagateEquivalences(classes, colRefs));
                }

                return acc;
            }

            case ScaLogical { Operator: LogicalBoolOp.Not, Children: [var child] }:
            {
                if (child is ScaComp { IsNullSafe: false } negatedComparison
                    && TryExtractVariableComparison(negatedComparison, colRefs) is { } negated)
                {
                    return Empty.AndComparison(negated.Col, negated.Expr, (LessMask | EqualMask | GreaterMask) ^ negated.Mask);
                }

                if (child is ScaIsNull { Child: ScaColRef isNullCol } isNullInner)
                {
                    return Empty.Constrain(isNullCol.ColRef, isNullInner.IsNotNull ? ConstraintDomain.NullOnly : ConstraintDomain.NotNull);
                }

                var twoValued = IsTwoValuedPredicate(child);
                var inner = ExtractCore(child, colRefs, classes);
                if (!inner.IsContradiction && inner._domains.Count == 1 && !inner._domains.First().Value.IsUnconstrained)
                {
                    var (col, dom) = inner._domains.First();
                    return Empty.Constrain(col, twoValued ? dom.ComplementTwoValued() : dom.ComplementWithoutNull());
                }

                if (twoValued && inner.IsContradiction)
                {
                    return Empty;
                }

                return Empty;
            }

            case ScaIsNull { Child: ScaColRef colRef } isNull:
                return Empty.Constrain(colRef.ColRef, isNull.IsNotNull ? ConstraintDomain.NotNull : ConstraintDomain.NullOnly);

            case ScaComp cmp when TryExtractVariableComparison(cmp, colRefs) is { } variableComparison:
                return (cmp.IsNullSafe ? Empty : Empty.Constrain(variableComparison.Col, ConstraintDomain.NotNull))
                    .AndComparison(variableComparison.Col, variableComparison.Expr, variableComparison.Mask);

            case ScaComp { Left: ScaColRef lCol, Right: ScaColRef rCol, IsNullSafe: false }:
                return Empty.Constrain(lCol.ColRef, ConstraintDomain.NotNull).Constrain(rCol.ColRef, ConstraintDomain.NotNull);

            case ScaComp { Left: ScaColRef lCol, Right: ScaConst rConst } cmp:
            {
                var rVal = rConst.IsNull ? null : rConst.Value;
                if (!CanExtractExactDomain(lCol.ColRef, rVal, colRefs))
                {
                    return Empty;
                }

                return Empty.Constrain(lCol.ColRef, ConstraintDomain.FromComparison(cmp.Operator, rVal, cmp.IsNullSafe));
            }

            case ScaComp { Left: ScaConst lConst, Right: ScaColRef rCol } cmp:
            {
                var lVal = lConst.IsNull ? null : lConst.Value;
                if (!CanExtractExactDomain(rCol.ColRef, lVal, colRefs))
                {
                    return Empty;
                }

                return Empty.Constrain(rCol.ColRef, ConstraintDomain.FromComparison(ScalarOp.FlipComparison(cmp.Operator), lVal, cmp.IsNullSafe));
            }

            case ScaComp { Left: ScaConst lConst, Right: ScaConst rConst } cmp:
                return EvaluateConstComparison(cmp.Operator, lConst, rConst, cmp.IsNullSafe) ? Empty : Contradiction;

            case ScaLike { Column: ScaColRef likeCol, Pattern: ScaConst { IsNull: false, Value: string pat }, IsNot: false }
                when ExtractLikePrefix(pat) is { Length: > 0 } prefix:
            {
                if (!CanExtractExactDomain(likeCol.ColRef, prefix, colRefs))
                {
                    return Empty;
                }

                var prop = Empty.Constrain(likeCol.ColRef, ConstraintDomain.FromComparison(ComparisonOperator.GreaterThanOrEqual, prefix, isNullSafe: false));
                if (colRefs?.Get(likeCol.ColRef).Type?.Collation is { IsBinary: true } && prefix[^1] < char.MaxValue)
                {
                    var upper = string.Concat(prefix.AsSpan(0, prefix.Length - 1), ((char)(prefix[^1] + 1)).ToString());
                    prop = prop.Constrain(likeCol.ColRef, ConstraintDomain.FromComparison(ComparisonOperator.LessThan, upper, isNullSafe: false));
                }

                return prop;
            }

            case ScaBetween { Column: ScaColRef btwCol, Low: ScaConst low, High: ScaConst high } btw:
            {
                var lowVal = low.IsNull ? null : low.Value;
                var highVal = high.IsNull ? null : high.Value;
                if (!CanExtractExactDomain(btwCol.ColRef, lowVal, colRefs)
                    || !CanExtractExactDomain(btwCol.ColRef, highVal, colRefs))
                {
                    return Empty;
                }

                return Empty.Constrain(btwCol.ColRef, ConstraintDomain.FromBetween(lowVal, highVal, btw.IsNot));
            }

            case ScaInList { Column: ScaColRef inCol } inList when inList.Values.All(v => v is ScaConst):
            {
                var values = inList.Values.Cast<ScaConst>().Select(c => c.IsNull ? null : c.Value).ToList();
                if (values.Any(v => !CanExtractExactDomain(inCol.ColRef, v, colRefs)))
                {
                    return Empty;
                }

                return Empty.Constrain(inCol.ColRef, ConstraintDomain.FromInList(values, inList.IsNot));
            }

            default:
                return Empty;
        }
    }

    private readonly record struct VariableComparison(ColRefId Col, ScalarOp Expr, int Mask);

    private static VariableComparison? TryExtractVariableComparison(ScaComp cmp, ColRefTable? colRefs)
    {
        if (colRefs is null)
        {
            return null;
        }

        var mask = ComparisonMask(cmp.Operator, cmp.IsNullSafe);
        ScaColRef column;
        ScalarOp other;
        if (cmp.Left is ScaColRef leftColumn)
        {
            column = leftColumn;
            other = cmp.Right;
        }
        else if (cmp.Right is ScaColRef rightColumn)
        {
            column = rightColumn;
            other = cmp.Left;
            mask = CommuteMask(mask);
        }
        else
        {
            return null;
        }

        var hasVariable = false;
        var resolved = ResolveVariableExpression(other, colRefs, ref hasVariable);
        if (resolved is null || !hasVariable)
        {
            return null;
        }

        return ScalarTypeBinder.ComparisonKeepsOperandBare(column, resolved, colRefs)
            ? new VariableComparison(column.ColRef, resolved, mask)
            : null;
    }

    private static ScalarOp? ResolveVariableExpression(ScalarOp expr, ColRefTable colRefs, ref bool hasVariable)
    {
        switch (expr)
        {
            case ScaParam param:
            {
                var type = param.Type ?? (colRefs.VariableTypes.TryGetValue(param.Name, out var declared) ? declared : null);
                if (type is null)
                {
                    return null;
                }

                hasVariable = true;
                return param with { Type = type };
            }

            case ScaConst { IsNull: false }:
                return expr;

            case ScaArithmetic { Operator: "Subtract", Left: ScaConst { Value: 0 } }:
                return null;

            case ScaArithmetic arithmetic:
            {
                var left = ResolveVariableExpression(arithmetic.Left, colRefs, ref hasVariable);
                var right = ResolveVariableExpression(arithmetic.Right, colRefs, ref hasVariable);
                return left is null || right is null ? null : arithmetic with { Left = left, Right = right };
            }

            case ScaConvert convert:
            {
                var child = ResolveVariableExpression(convert.Child, colRefs, ref hasVariable);
                return child is null ? null : convert with { Child = child };
            }

            case ScaIntrinsic intrinsic when SemanticCacheFreeBuiltins.Contains(intrinsic.FunctionName):
            {
                var arguments = new List<ScalarOp>(intrinsic.Arguments.Count);
                foreach (var argument in intrinsic.Arguments)
                {
                    var resolvedArgument = ResolveVariableExpression(argument, colRefs, ref hasVariable);
                    if (resolvedArgument is null)
                    {
                        return null;
                    }

                    arguments.Add(resolvedArgument);
                }

                return intrinsic with { Arguments = EquatableList.From(arguments) };
            }

            default:
                return null;
        }
    }

    private static bool IsEqualityMask(int mask) => mask is EqualMask or NullSafeEqualMask;

    private static int ComparisonMask(ComparisonOperator op, bool isNullSafe = false) => op switch
    {
        ComparisonOperator.Equal when isNullSafe => NullSafeEqualMask,
        ComparisonOperator.NotEqual when isNullSafe => NullSafeNotEqualMask,
        ComparisonOperator.LessThan => LessMask,
        ComparisonOperator.Equal => EqualMask,
        ComparisonOperator.LessThanOrEqual => LessMask | EqualMask,
        ComparisonOperator.GreaterThan => GreaterMask,
        ComparisonOperator.NotEqual => LessMask | GreaterMask,
        _ => EqualMask | GreaterMask,
    };

    private static int CommuteMask(int mask) =>
        (mask & ~(LessMask | GreaterMask)) | ((mask & LessMask) != 0 ? GreaterMask : 0) | ((mask & GreaterMask) != 0 ? LessMask : 0);

    private static bool CanExtractExactDomain(ColRefId col, object? value, ColRefTable? colRefs)
    {
        if (value is null || colRefs is null)
        {
            return true;
        }

        var colType = colRefs.Get(col).Type;
        if (colType is null)
        {
            return true;
        }

        if (colType.Category is TypeInference.SqlTypeCategory.Real or TypeInference.SqlTypeCategory.Float)
        {
            return false;
        }

        if (colType.IsStringFamily && value is not string)
        {
            return false;
        }

        if (colType.IsStringFamily && value is string text
            && !Engine.Cardinality.EngineSqlSortOrder.StringDomainOrderIsModelled(colType, text))
        {
            return false;
        }

        if (colType.IsNumericFamily && value is string)
        {
            return false;
        }

        return true;
    }

    private static bool IsTwoValuedPredicate(ScalarOp op) => op switch
    {
        ScaIsNull => true,
        ScaComp { IsNullSafe: true } => true,
        ScaConst { Value: bool } => true,
        ScaLogical { Operator: LogicalBoolOp.Not, Children: [var inner] } => IsTwoValuedPredicate(inner),
        ScaLogical { Operator: LogicalBoolOp.And or LogicalBoolOp.Or } logical =>
            logical.Children.Count > 0 && logical.Children.All(IsTwoValuedPredicate),
        _ => false,
    };

    private static bool EvaluateConstComparison(ComparisonOperator op, ScaConst left, ScaConst right, bool isNullSafe)
    {
        if (left.IsNull || right.IsNull)
        {
            return isNullSafe && op switch
            {
                ComparisonOperator.Equal => left.IsNull && right.IsNull,
                ComparisonOperator.NotEqual => left.IsNull != right.IsNull,
                _ => false,
            };
        }

        var cmp = ConstraintBound.FromValue(left.Value, true).CompareTo(ConstraintBound.FromValue(right.Value, true));
        return op switch
        {
            ComparisonOperator.Equal => cmp == 0,
            ComparisonOperator.NotEqual => cmp != 0,
            ComparisonOperator.LessThan => cmp < 0,
            ComparisonOperator.LessThanOrEqual => cmp <= 0,
            ComparisonOperator.GreaterThan => cmp > 0,
            ComparisonOperator.GreaterThanOrEqual => cmp >= 0,
            _ => true,
        };
    }

    private static string ExtractLikePrefix(string pattern)
    {
        var idx = pattern.IndexOfAny(['%', '_', '[']);
        return idx < 0 ? pattern : pattern[..idx];
    }
}
