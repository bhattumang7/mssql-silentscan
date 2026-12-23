using Microsoft.SqlServer.TransactSql.ScriptDom;
using SilentScan.Core.Catalog;
using SilentScan.Core.Optimizer.Algebrizer;
using SilentScan.Core.Optimizer.Cardinality;
using SilentScan.Core.Parsing;
using SilentScan.Core.TypeInference;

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
        ColRefSet inputColumns,
        ColRefEquivalenceClasses? equivalences = null,
        ColRefTable? colRefs = null)
    {
        ArgumentNullException.ThrowIfNull(pred);

        var bound = Bind(pred);
        return ExtractFromBoundScalar(bound, inputColumns, equivalences, colRefs, RejectedInputColumns(bound, inputColumns));
    }

    public static ConstraintProperty ExtractWithResidual(
        ScalarOp pred,
        ColRefSet inputColumns,
        ColRefEquivalenceClasses? equivalences,
        ColRefTable? colRefs,
        out IReadOnlyList<ScalarOp> residual)
    {
        ArgumentNullException.ThrowIfNull(pred);

        var bound = Bind(pred);
        var mergedEq = CollectEquivalences(bound, inputColumns, equivalences ?? ColRefEquivalenceClasses.Empty);
        var conjuncts = new List<ScalarOp>();
        PredicateConjuncts.CollectConstraintConjuncts(bound, conjuncts);
        var consumed = new List<ScalarOp>();
        var unconsumed = new List<ScalarOp>();
        foreach (var conjunct in conjuncts.SelectMany(SplitRange))
        {
            (IsConsumed(conjunct, inputColumns, colRefs, mergedEq) ? consumed : unconsumed).Add(conjunct);
        }

        residual = unconsumed;
        return ExtractCore(new ScaLogical(LogicalBoolOp.And, EquatableList.From(consumed)), inputColumns, colRefs, mergedEq)
            .AndNotNullColumns(RejectedInputColumns(bound, inputColumns))
            .PropagateEquivalences(mergedEq, colRefs);
    }

    private static ScalarOp Bind(ScalarOp pred) =>
        LiteralBindingScope.Current == LiteralBinding.SimpleParameterized ? LiteralParameterizer.Apply(pred) : pred;

    private static ColRefSet RejectedInputColumns(ScalarOp pred, ColRefSet inputColumns) =>
        ColRefSet.From(pred.UsedColRefs().ToList().Where(column => inputColumns.Contains(column) && pred.IsNullRejecting(column)));

    private static IEnumerable<ScalarOp> SplitRange(ScalarOp conjunct) => conjunct is ScaBetween { IsNot: false } range
        ?
        [
            new ScaComp(ComparisonOperator.GreaterThanOrEqual, range.Column, range.Low),
            new ScaComp(ComparisonOperator.LessThanOrEqual, range.Column, range.High),
        ]
        : [conjunct];

    private static bool IsConsumed(
        ScalarOp conjunct,
        ColRefSet inputColumns,
        ColRefTable? colRefs,
        ColRefEquivalenceClasses classes)
    {
        if (TryExtractOuterComparison(conjunct, inputColumns, colRefs) is not null || IsInputEquality(conjunct, inputColumns))
        {
            return true;
        }

        if (conjunct is ScaConst constant)
        {
            return IsFalseOrNullPredicate(constant);
        }

        var columns = conjunct.UsedColRefs().ToList();
        return columns.Count > 0
            && inputColumns.Contains(columns[0])
            && columns.TrueForAll(column => column == columns[0] || classes.AreEquivalent(columns[0], column))
            && BuildsInterval(conjunct, inputColumns, colRefs, classes, residualWanted: true);
    }

    private static bool IsInputEquality(ScalarOp pred, ColRefSet inputColumns) =>
        pred is ScaComp { Operator: ComparisonOperator.Equal, Left: ScaColRef left, Right: ScaColRef right }
        && inputColumns.Contains(left.ColRef)
        && inputColumns.Contains(right.ColRef);

    internal static bool IsFalseOrNullPredicate(ScaConst constant) =>
        constant is { IsNull: false, Value: false }
        || (constant.IsNull && constant.Type is null or { Category: SqlTypeCategory.Bit });

    private static ConstraintProperty ExtractFromBoundScalar(
        ScalarOp pred,
        ColRefSet inputColumns,
        ColRefEquivalenceClasses? equivalences,
        ColRefTable? colRefs,
        ColRefSet notNullColumns)
    {
        var mergedEq = CollectEquivalences(pred, inputColumns, equivalences ?? ColRefEquivalenceClasses.Empty);
        return ExtractCore(pred, inputColumns, colRefs, mergedEq)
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

    private static ColRefEquivalenceClasses CollectEquivalences(ScalarOp pred, ColRefSet inputColumns, ColRefEquivalenceClasses eq)
    {
        switch (pred)
        {
            case ScaLogical { Operator: LogicalBoolOp.And } andOp:
                foreach (var child in andOp.Children)
                {
                    eq = CollectEquivalences(child, inputColumns, eq);
                }

                return eq;

            case ScaComp { Operator: ComparisonOperator.Equal, Left: ScaColRef l, Right: ScaColRef r }
                when l.ColRef != r.ColRef && inputColumns.Contains(l.ColRef) && inputColumns.Contains(r.ColRef):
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
        var inputColumns = ColRefSet.From(bindings.Select(binding => binding.ColRef));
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
            var checkProp = ExtractFromBoundScalar(boundScalar, inputColumns, null, colRefs, ColRefSet.Empty);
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
        ColRefTable colRefs) =>
        ExtractFromFilterDefinition(filterDefinition, bindings, colRefs, out _);

    public static ConstraintProperty ExtractFromFilterDefinition(
        string? filterDefinition,
        IReadOnlyList<ColumnBinding> bindings,
        ColRefTable colRefs,
        out bool hasResidual)
    {
        hasResidual = false;
        if (BindFilterDefinition(filterDefinition, bindings, colRefs) is not { } boundScalar)
        {
            return Empty;
        }

        var inputColumns = ColRefSet.From(bindings.Select(binding => binding.ColRef));
        var conjuncts = new List<ScalarOp>();
        PredicateConjuncts.CollectConstraintConjuncts(boundScalar, conjuncts);
        hasResidual = conjuncts.Any(conjunct =>
            conjunct is ScaLike
            || !BuildsInterval(conjunct, inputColumns, colRefs, ColRefEquivalenceClasses.Empty, residualWanted: false));
        return ExtractFromScalar(boundScalar, inputColumns, colRefs: colRefs);
    }

    public static ScalarOp? BindFilterDefinition(
        string? filterDefinition,
        IReadOnlyList<ColumnBinding> bindings,
        ColRefTable colRefs)
    {
        ArgumentNullException.ThrowIfNull(bindings);

        if (string.IsNullOrWhiteSpace(filterDefinition))
        {
            return null;
        }

        var parsed = SqlScriptParser.ParseText("filter", $"SELECT 1 WHERE {filterDefinition};");
        if (parsed.HasErrors
            || parsed.Fragment is not TSqlScript { Batches: [{ Statements: [SelectStatement { QueryExpression: QuerySpecification { WhereClause.SearchCondition: { } boolExpr } }] }] })
        {
            return null;
        }

        var colMap = new Dictionary<string, ColRefId>(StringComparer.OrdinalIgnoreCase);
        foreach (var b in bindings)
        {
            colMap[b.ColumnName] = b.ColRef;
        }

        return SqlAlgebrizer.BindStandaloneFilter(boolExpr, colMap, colRefs);
    }

    private static bool SpansClasses(ScalarOp pred, ColRefEquivalenceClasses classes)
    {
        var columns = pred.UsedColRefs().ToList();
        return columns.Count > 1 && columns.Any(column => !classes.AreEquivalent(columns[0], column));
    }

    private static ConstraintProperty ExtractCore(
        ScalarOp pred,
        ColRefSet inputColumns,
        ColRefTable? colRefs,
        ColRefEquivalenceClasses classes)
    {
        if (TryExtractOuterComparison(pred, inputColumns, colRefs) is { } outer)
        {
            var isNullSafe = (outer.Mask & ~(LessMask | EqualMask | GreaterMask)) != 0;
            return (isNullSafe ? Empty : Empty.Constrain(outer.Col, ConstraintDomain.NotNull))
                .AndComparison(outer.Col, outer.Expr, outer.Mask);
        }

        if (pred is not ScaLogical { Operator: LogicalBoolOp.And } && !ReadsInputFirst(pred, inputColumns))
        {
            return Empty;
        }

        switch (pred)
        {
            case ScaConst { IsNull: false, Value: bool b }:
                return b ? Empty : Contradiction;

            case ScaConst constant when IsFalseOrNullPredicate(constant):
                return Contradiction;

            case ScaLogical { Operator: LogicalBoolOp.And } andOp:
            {
                var acc = Empty;
                var conjuncts = new List<ScalarOp>();
                PredicateConjuncts.CollectConstraintConjuncts(andOp, conjuncts);
                foreach (var child in conjuncts)
                {
                    acc = acc.Intersect(ExtractCore(child, inputColumns, colRefs, classes));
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
                if (orOp.Children.Count == 0 || !orOp.Children.All(child => BuildsInterval(child, inputColumns, colRefs, classes, residualWanted: false)))
                {
                    return Empty;
                }

                var acc = ExtractCore(orOp.Children[0], inputColumns, colRefs, classes).PropagateEquivalences(classes, colRefs);
                for (var i = 1; i < orOp.Children.Count; i++)
                {
                    acc = acc.Union(ExtractCore(orOp.Children[i], inputColumns, colRefs, classes).PropagateEquivalences(classes, colRefs));
                }

                return acc;
            }

            case ScaLogical { Operator: LogicalBoolOp.Not, Children: [var child] }:
            {
                if (child is ScaIsNull { Child: ScaColRef isNullCol } isNullInner)
                {
                    return Empty.Constrain(isNullCol.ColRef, isNullInner.IsNotNull ? ConstraintDomain.NullOnly : ConstraintDomain.NotNull);
                }

                var twoValued = IsTwoValuedPredicate(child);
                var inner = ExtractCore(child, inputColumns, colRefs, classes);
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

            case ScaComp { Left: ScaColRef lCol, Right: ScaColRef rCol, IsNullSafe: false }
                when inputColumns.Contains(lCol.ColRef) && inputColumns.Contains(rCol.ColRef):
                return Empty.Constrain(lCol.ColRef, ConstraintDomain.NotNull).Constrain(rCol.ColRef, ConstraintDomain.NotNull);

            case ScaComp { Left: ScaColRef lCol, Right: ScaConst rConst } cmp:
            {
                var rVal = rConst.IsNull ? null : ColumnValue(lCol.ColRef, rConst.Value, colRefs);
                if (!CanExtractExactDomain(lCol.ColRef, rConst, rVal, colRefs))
                {
                    return Empty;
                }

                return Empty.Constrain(lCol.ColRef, ConstraintDomain.FromComparison(cmp.Operator, rVal, cmp.IsNullSafe));
            }

            case ScaComp { Left: ScaConst lConst, Right: ScaColRef rCol } cmp:
            {
                var lVal = lConst.IsNull ? null : ColumnValue(rCol.ColRef, lConst.Value, colRefs);
                if (!CanExtractExactDomain(rCol.ColRef, lConst, lVal, colRefs))
                {
                    return Empty;
                }

                return Empty.Constrain(rCol.ColRef, ConstraintDomain.FromComparison(ScalarOp.FlipComparison(cmp.Operator), lVal, cmp.IsNullSafe));
            }

            case ScaComp { Left: ScaConst lConst, Right: ScaConst rConst } cmp:
                return EvaluateConstComparison(cmp.Operator, lConst, rConst, cmp.IsNullSafe) ? Empty : Contradiction;

            case ScaLike { Column: ScaColRef orderedLike, Pattern: ScaConst { IsNull: false, Value: string orderedPattern }, IsNot: false } like
                when ConstraintValueOrder.Active && colRefs?.Get(orderedLike.ColRef).Type is { IsStringFamily: true } likeType:
                return LikeRange(orderedLike.ColRef, orderedPattern, like.Escape, likeType);

            case ScaBetween { IsNot: false } range when ConstraintValueOrder.Active && (range.Low is not ScaConst || range.High is not ScaConst):
                return ExtractCore(new ScaLogical(LogicalBoolOp.And, EquatableList.From(SplitRange(range).ToList())), inputColumns, colRefs, classes);

            case ScaLike { Column: ScaColRef likeCol, Pattern: ScaConst { IsNull: false, Value: string pat } likeConst, IsNot: false }
                when ExtractLikePrefix(pat) is { Length: > 0 } prefix && !IsTemporalColumn(likeCol.ColRef, colRefs):
            {
                if (!CanExtractExactDomain(likeCol.ColRef, likeConst, prefix, colRefs))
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
                var lowVal = low.IsNull ? null : ColumnValue(btwCol.ColRef, low.Value, colRefs);
                var highVal = high.IsNull ? null : ColumnValue(btwCol.ColRef, high.Value, colRefs);
                if (!CanExtractExactDomain(btwCol.ColRef, low, lowVal, colRefs)
                    || !CanExtractExactDomain(btwCol.ColRef, high, highVal, colRefs))
                {
                    return Empty;
                }

                return Empty.Constrain(btwCol.ColRef, ConstraintDomain.FromBetween(lowVal, highVal, btw.IsNot));
            }

            case ScaInList { Column: ScaColRef inCol } inList when inList.Values.All(v => v is ScaConst):
            {
                var constants = inList.Values.Cast<ScaConst>().ToList();
                var values = constants.Select(c => c.IsNull ? null : ColumnValue(inCol.ColRef, c.Value, colRefs)).ToList();
                if (constants.Where((c, i) => !CanExtractExactDomain(inCol.ColRef, c, values[i], colRefs)).Any())
                {
                    return Empty;
                }

                return Empty.Constrain(inCol.ColRef, ConstraintDomain.FromInList(values, inList.IsNot));
            }

            default:
                return Empty;
        }
    }

    private static bool BuildsInterval(
        ScalarOp pred,
        ColRefSet inputColumns,
        ColRefTable? colRefs,
        ColRefEquivalenceClasses classes,
        bool residualWanted)
    {
        bool Builds(ScalarOp child) => BuildsInterval(child, inputColumns, colRefs, classes, residualWanted);
        bool Accepts(ColRefId column, ScaConst constant) =>
            constant.IsNull
            || (residualWanted
                ? EngineBuildsInterval(column, constant, colRefs)
                : CanExtractExactDomain(column, constant, ColumnValue(column, constant.Value, colRefs), colRefs));

        return pred switch
        {
            ScaConst => true,
            ScaLogical { Operator: LogicalBoolOp.And } andOp =>
                ConjunctionBuildsInterval(andOp, inputColumns, colRefs, classes, residualWanted),
            ScaLogical logical => logical.Children.All(Builds),
            ScaIsNull { Child: ScaColRef } => true,
            ScaComp { Left: ScaColRef column, Right: ScaConst value } => Accepts(column.ColRef, value),
            ScaComp { Left: ScaConst value, Right: ScaColRef column } => Accepts(column.ColRef, value),
            ScaBetween { Column: ScaColRef column, Low: ScaConst low, High: ScaConst high } =>
                Accepts(column.ColRef, low) && Accepts(column.ColRef, high),
            ScaInList { Column: ScaColRef column } inList =>
                inList.Values.All(value => value is ScaConst constant && Accepts(column.ColRef, constant)),
            ScaLike { Column: ScaColRef column, Pattern: ScaConst { IsNull: false, Value: string pattern } constant, IsNot: false } =>
                !residualWanted && ExtractLikePrefix(pattern).Length > 0 && EngineBuildsInterval(column.ColRef, constant, colRefs),
            _ => false,
        };
    }

    private static bool ConjunctionBuildsInterval(
        ScaLogical andOp,
        ColRefSet inputColumns,
        ColRefTable? colRefs,
        ColRefEquivalenceClasses classes,
        bool residualWanted)
    {
        var conjuncts = new List<ScalarOp>();
        PredicateConjuncts.CollectConstraintConjuncts(andOp, conjuncts);
        var accumulated = Empty;
        foreach (var conjunct in conjuncts)
        {
            if (!BuildsInterval(conjunct, inputColumns, colRefs, classes, residualWanted))
            {
                return false;
            }

            accumulated = accumulated.Intersect(ExtractCore(conjunct, inputColumns, colRefs, classes));
            if (accumulated.IsContradiction)
            {
                return true;
            }
        }

        return true;
    }

    private static bool ReadsInputFirst(ScalarOp pred, ColRefSet inputColumns)
    {
        var columns = pred.UsedColRefs().ToList();
        return columns.Count == 0 || inputColumns.Contains(columns[0]);
    }

    private readonly record struct VariableComparison(ColRefId Col, ScalarOp Expr, int Mask);

    private static VariableComparison? TryExtractOuterComparison(ScalarOp pred, ColRefSet inputColumns, ColRefTable? colRefs)
    {
        var negated = pred is ScaLogical { Operator: LogicalBoolOp.Not, Children: [ScaComp { IsNullSafe: false }] };
        var comparison = negated ? (ScaComp)((ScaLogical)pred).Children[0] : pred as ScaComp;
        if (comparison is null || colRefs is null)
        {
            return null;
        }

        var leftIsOuter = IsOuterOperand(comparison.Left, inputColumns);
        if (leftIsOuter == IsOuterOperand(comparison.Right, inputColumns))
        {
            return null;
        }

        if ((leftIsOuter ? comparison.Right : comparison.Left) is not ScaColRef column
            || !inputColumns.Contains(column.ColRef)
            || ResolveOuterExpression(leftIsOuter ? comparison.Left : comparison.Right, colRefs) is not { } resolved
            || !ScalarTypeBinder.ComparisonKeepsOperandBare(column, resolved, colRefs))
        {
            return null;
        }

        var mask = ComparisonMask(comparison.Operator, comparison.IsNullSafe);
        if (leftIsOuter)
        {
            mask = CommuteMask(mask);
        }

        return new VariableComparison(column.ColRef, resolved, negated ? (LessMask | EqualMask | GreaterMask) ^ mask : mask);
    }

    private static bool IsOuterOperand(ScalarOp operand, ColRefSet inputColumns) =>
        !IsFoldedConstant(operand) && !operand.UsedColRefs().Overlaps(inputColumns);

    private static bool IsFoldedConstant(ScalarOp expr) => expr switch
    {
        ScaConst => true,
        ScaConvert convert => !IsLargeObject(convert.TargetType) && IsFoldedConstant(convert.Child),
        ScaCollate collate => IsFoldedConstant(collate.Child),
        ScaArithmetic arithmetic => IsFoldedConstant(arithmetic.Left) && IsFoldedConstant(arithmetic.Right),
        ScaIntrinsic intrinsic => intrinsic.Arguments.Count > 0 && intrinsic.Arguments.All(IsFoldedConstant),
        _ => false,
    };

    private static ScalarOp? ResolveOuterExpression(ScalarOp expr, ColRefTable colRefs)
    {
        switch (expr)
        {
            case ScaParam param:
            {
                var type = param.Type ?? (colRefs.VariableTypes.TryGetValue(param.Name, out var declared) ? declared : null);
                return type is null ? null : param with { Type = type };
            }

            case ScaArithmetic { Operator: "Subtract", Left: ScaConst { Value: 0 } }:
            case ScaSubquery or ScaAggFunc or ScaUnsupported:
                return null;

            case ScaArithmetic arithmetic:
            {
                var left = ResolveOuterExpression(arithmetic.Left, colRefs);
                var right = ResolveOuterExpression(arithmetic.Right, colRefs);
                return left is null || right is null ? null : arithmetic with { Left = left, Right = right };
            }

            case ScaConvert convert:
                return ResolveOuterExpression(convert.Child, colRefs) is { } converted ? convert with { Child = converted } : null;

            case ScaCollate collate:
                return ResolveOuterExpression(collate.Child, colRefs) is { } collated ? collate with { Child = collated } : null;

            case ScaIntrinsic intrinsic when MatchesRepeatedCall(intrinsic.FunctionName):
            {
                var arguments = new List<ScalarOp>(intrinsic.Arguments.Count);
                foreach (var argument in intrinsic.Arguments)
                {
                    if (ResolveOuterExpression(argument, colRefs) is not { } resolved)
                    {
                        return null;
                    }

                    arguments.Add(resolved);
                }

                return intrinsic with { FunctionName = intrinsic.FunctionName.ToUpperInvariant(), Arguments = EquatableList.From(arguments) };
            }

            case ScaIntrinsic:
                return null;

            default:
                return expr;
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

    private static bool IsLargeObject(SqlType type) =>
        type.IsMax || type.Category is SqlTypeCategory.Text or SqlTypeCategory.NText or SqlTypeCategory.Image or SqlTypeCategory.Xml;

    private static bool EngineBuildsInterval(ColRefId col, ScaConst constant, ColRefTable? colRefs)
    {
        if (constant.Type is not { } constantType)
        {
            return true;
        }

        var converted = constantType.IsStringFamily && colRefs?.Get(col).Type is { IsStringFamily: false } columnType
            ? columnType
            : constantType;
        return !IsLargeObject(converted);
    }

    private static bool IsTemporalColumn(ColRefId col, ColRefTable? colRefs) =>
        colRefs?.Get(col).Type is { } type && TemporalConstant.IsTemporal(type);

    private static object? ColumnValue(ColRefId col, object? value, ColRefTable? colRefs)
    {
        if (value is null || colRefs?.Get(col).Type is not { } type)
        {
            return value;
        }

        if (TemporalConstant.IsTemporal(type))
        {
            return TemporalConstant.TryCreate(type, value) ?? value;
        }

        return ConstraintValueOrder.Active && value is string text && ConstraintValueOrder.Order(type, text) is { } ordered ? ordered : value;
    }

    private static bool CanExtractExactDomain(ColRefId col, ScaConst constant, object? value, ColRefTable? colRefs)
    {
        if (value is null)
        {
            return true;
        }

        if (!EngineBuildsInterval(col, constant, colRefs))
        {
            return false;
        }

        if (value is OrderedConstant)
        {
            return true;
        }

        var colType = colRefs?.Get(col).Type;
        if (colType is null)
        {
            return true;
        }

        if (TemporalConstant.IsTemporal(colType) && value is not TemporalConstant)
        {
            return false;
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

        var temporal = new[] { left.Type, right.Type }.FirstOrDefault(type => type is not null && TemporalConstant.IsTemporal(type));
        object? Typed(object? value) => temporal is null || value is null ? value : TemporalConstant.TryCreate(temporal, value) ?? value;
        var cmp = ConstraintBound.FromValue(Typed(left.Value), true).CompareTo(ConstraintBound.FromValue(Typed(right.Value), true));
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

    private static ConstraintProperty LikeRange(ColRefId column, string pattern, ScalarOp? escapeOp, SqlType type)
    {
        char? escape = escapeOp is ScaConst { Value: string { Length: 1 } escapeText } ? escapeText[0] : null;
        if ((escapeOp is not null && escape is null) || !ConstraintValueOrder.IsModelled(type))
        {
            return Empty;
        }

        string? low = null;
        string? high = null;
        if (Engine.Cardinality.EngineSqlSortOrder.WideBinarySortIdOf(type) is { } wideId)
        {
            var wide = Engine.Cardinality.LikeRangeBounds.ComputeWide(pattern, escape, wideId);
            (low, high) = (wide.Low, wide.High);
        }
        else if (!type.IsUnicodeString
            && Engine.Cardinality.EngineSqlSortOrder.SortKeyIdOf(type.Collation) is { } sortId
            && Engine.Cardinality.LikeRangeBounds.TryCompute(pattern, escape, sortId, out var bytes))
        {
            low = bytes.Low is null ? null : System.Text.Encoding.Latin1.GetString(bytes.Low);
            high = bytes.High is null ? null : System.Text.Encoding.Latin1.GetString(bytes.High);
        }

        var result = Empty;
        if (low is not null && ConstraintValueOrder.Order(type, low) is { } lowValue)
        {
            result = result.Constrain(column, ConstraintDomain.FromComparison(ComparisonOperator.GreaterThanOrEqual, lowValue, isNullSafe: false));
        }

        if (high is not null && ConstraintValueOrder.Order(type, high) is { } highValue)
        {
            result = result.Constrain(column, ConstraintDomain.FromComparison(ComparisonOperator.LessThan, highValue, isNullSafe: false));
        }

        return result;
    }

    private static string ExtractLikePrefix(string pattern)
    {
        var idx = pattern.IndexOfAny(['%', '_', '[']);
        return idx < 0 ? pattern : pattern[..idx];
    }
}
