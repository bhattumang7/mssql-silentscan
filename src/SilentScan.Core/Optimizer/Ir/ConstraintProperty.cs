using Microsoft.SqlServer.TransactSql.ScriptDom;
using SilentScan.Core.Catalog;
using SilentScan.Core.Optimizer.Algebrizer;
using SilentScan.Core.Optimizer.Cardinality;
using SilentScan.Core.Parsing;

namespace SilentScan.Core.Optimizer.Ir;

public sealed class ConstraintProperty
{
    public static readonly ConstraintProperty Empty = new(new Dictionary<ColRefId, ConstraintDomain>(), false);

    public static readonly ConstraintProperty Contradiction = new(new Dictionary<ColRefId, ConstraintDomain>(), true);

    private readonly Dictionary<ColRefId, ConstraintDomain> _domains;

    private ConstraintProperty(Dictionary<ColRefId, ConstraintDomain> domains, bool isContradiction)
    {
        _domains = domains;
        IsContradiction = isContradiction;
    }

    public bool IsContradiction { get; }

    public IReadOnlyDictionary<ColRefId, ConstraintDomain> Domains => _domains;

    public ConstraintDomain GetDomain(ColRefId colRef) =>
        IsContradiction
            ? ConstraintDomain.Contradiction
            : _domains.TryGetValue(colRef, out var dom) ? dom : ConstraintDomain.Unconstrained;

    public ConstraintProperty Constrain(ColRefId colRef, ConstraintDomain domain)
    {
        if (IsContradiction || domain.IsContradiction)
        {
            return Contradiction;
        }

        var next = new Dictionary<ColRefId, ConstraintDomain>(_domains);
        var existing = next.TryGetValue(colRef, out var cur) ? cur : ConstraintDomain.Unconstrained;
        var intersected = existing.Intersect(domain);
        if (intersected.IsContradiction)
        {
            return Contradiction;
        }

        if (!intersected.IsUnconstrained)
        {
            next[colRef] = intersected;
        }

        return new ConstraintProperty(next, false);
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

        return result;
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
                if (!u.IsUnconstrained)
                {
                    result[col] = u;
                }
            }
        }

        return new ConstraintProperty(result, false);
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

        return true;
    }

    public static ConstraintProperty ExtractFromScalar(ScalarOp pred, ColRefEquivalenceClasses? equivalences = null)
    {
        ArgumentNullException.ThrowIfNull(pred);

        var prop = ExtractCore(pred);
        if (prop.IsContradiction || equivalences is null || equivalences.Classes.Count == 0)
        {
            return prop;
        }

        foreach (var eqClass in equivalences.Classes)
        {
            var members = eqClass.ToList();
            if (members.Count < 2)
            {
                continue;
            }

            var combined = ConstraintDomain.Unconstrained;
            foreach (var m in members)
            {
                combined = combined.Intersect(prop.GetDomain(m));
            }

            foreach (var m in members)
            {
                prop = prop.Constrain(m, combined);
                if (prop.IsContradiction)
                {
                    return Contradiction;
                }
            }
        }

        return prop;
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
                result = result.Constrain(b.ColRef, ConstraintDomain.NotNull);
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

            var parsed = SqlScriptParser.ParseText(check.ConstraintName, $"SELECT 1 WHERE {check.DefinitionText};");
            if (parsed.HasErrors
                || parsed.Fragment is not TSqlScript { Batches: [{ Statements: [SelectStatement { QueryExpression: QuerySpecification { WhereClause.SearchCondition: { } boolExpr } }] }] })
            {
                continue;
            }

            var boundScalar = SqlAlgebrizer.BindStandaloneFilter(boolExpr, colMap, colRefs);
            var checkProp = ExtractFromScalar(boundScalar);
            foreach (var (col, dom) in checkProp.Domains)
            {
                if (colRefs.Get(col).IsNullable && !ExplicitlyForbidsNull(boundScalar, col))
                {
                    checkProp = new ConstraintProperty(
                        checkProp.Domains.ToDictionary(
                            kv => kv.Key,
                            kv => kv.Key == col ? kv.Value.Union(ConstraintDomain.NullOnly) : kv.Value),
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
        return ExtractFromScalar(boundScalar);
    }

    private static ConstraintProperty ExtractCore(ScalarOp pred)
    {
        switch (pred)
        {
            case ScaConst { IsNull: false, Value: bool b }:
                return b ? Empty : Contradiction;

            case ScaLogical { Operator: LogicalBoolOp.And } andOp:
            {
                var acc = Empty;
                foreach (var child in andOp.Children)
                {
                    acc = acc.Intersect(ExtractCore(child));
                    if (acc.IsContradiction)
                    {
                        return Contradiction;
                    }
                }

                return acc;
            }

            case ScaLogical { Operator: LogicalBoolOp.Or } orOp:
            {
                if (orOp.Children.Count == 0)
                {
                    return Empty;
                }

                var acc = ExtractCore(orOp.Children[0]);
                for (var i = 1; i < orOp.Children.Count; i++)
                {
                    acc = acc.Union(ExtractCore(orOp.Children[i]));
                }

                return acc;
            }

            case ScaLogical { Operator: LogicalBoolOp.Not, Children: [var child] }:
            {
                if (child is ScaIsNull { Child: ScaColRef isNullCol } isNullInner)
                {
                    return Empty.Constrain(isNullCol.ColRef, isNullInner.IsNotNull ? ConstraintDomain.NullOnly : ConstraintDomain.NotNull);
                }

                var inner = ExtractCore(child);
                if (!inner.IsContradiction && inner._domains.Count == 1)
                {
                    var (col, dom) = inner._domains.First();
                    return Empty.Constrain(col, dom.ComplementWithoutNull());
                }

                return Empty;
            }

            case ScaIsNull { Child: ScaColRef colRef } isNull:
                return Empty.Constrain(colRef.ColRef, isNull.IsNotNull ? ConstraintDomain.NotNull : ConstraintDomain.NullOnly);

            case ScaComp { Left: ScaColRef lCol, Right: ScaColRef rCol, IsNullSafe: false }:
                return Empty.Constrain(lCol.ColRef, ConstraintDomain.NotNull).Constrain(rCol.ColRef, ConstraintDomain.NotNull);

            case ScaComp { Left: ScaColRef lCol, Right: ScaConst rConst } cmp:
                return Empty.Constrain(lCol.ColRef, ConstraintDomain.FromComparison(cmp.Operator, rConst.IsNull ? null : rConst.Value, cmp.IsNullSafe));

            case ScaComp { Left: ScaConst lConst, Right: ScaColRef rCol } cmp:
                return Empty.Constrain(rCol.ColRef, ConstraintDomain.FromComparison(ScalarOp.FlipComparison(cmp.Operator), lConst.IsNull ? null : lConst.Value, cmp.IsNullSafe));

            case ScaComp { Left: ScaConst lConst, Right: ScaConst rConst } cmp:
                return EvaluateConstComparison(cmp.Operator, lConst, rConst, cmp.IsNullSafe) ? Empty : Contradiction;

            case ScaLike { Column: ScaColRef likeCol, Pattern: ScaConst { IsNull: false, Value: string pat }, IsNot: false }
                when ExtractLikePrefix(pat) is { Length: > 0 } prefix:
                return Empty.Constrain(likeCol.ColRef, ConstraintDomain.FromComparison(ComparisonOperator.GreaterThanOrEqual, prefix, isNullSafe: false));

            case ScaBetween { Column: ScaColRef btwCol, Low: ScaConst low, High: ScaConst high } btw:
                return Empty.Constrain(btwCol.ColRef, ConstraintDomain.FromBetween(low.IsNull ? null : low.Value, high.IsNull ? null : high.Value, btw.IsNot));

            case ScaInList { Column: ScaColRef inCol } inList when inList.Values.All(v => v is ScaConst):
                return Empty.Constrain(
                    inCol.ColRef,
                    ConstraintDomain.FromInList(inList.Values.Cast<ScaConst>().Select(c => c.IsNull ? null : c.Value), inList.IsNot));

            default:
                return Empty;
        }
    }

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
