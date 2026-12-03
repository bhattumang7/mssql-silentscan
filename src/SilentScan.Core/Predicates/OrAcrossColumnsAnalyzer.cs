using Microsoft.SqlServer.TransactSql.ScriptDom;
using SilentScan.Core.Catalog;
using SilentScan.Core.Lineage;
using SilentScan.Core.Rules;
using SilentScan.Core.TypeInference;

namespace SilentScan.Core.Predicates;

internal sealed record OrSite(
    OrAcrossColumnsForm Form,
    BooleanBinaryExpression Or,
    IReadOnlyList<BooleanExpression> Siblings,
    IReadOnlyList<NamedTableReference> Candidates,
    ScopeChain Chain,
    ModuleWalker Walker);

internal sealed class OrAcrossColumnsAnalyzer(string sourcePath, DatabaseCatalog catalog, IReadOnlyDictionary<string, SqlType?> variables)
{
    private readonly DirectColumnResolver _columns = new(catalog);

    private sealed record Binding(int Level, string Alias);

    private sealed record ArmOption(ColumnReferenceExpression Subject, IReadOnlyList<ScalarExpression> Operands, string Operator);

    private sealed record SourceColumn(Binding Binding, string Column);

    private sealed record ResolvedArm(string Column, bool ReadsOuter, SourceColumn? Source);

    public static IEnumerable<BooleanExpression> FlattenOr(BooleanExpression expression) => expression switch
    {
        BooleanBinaryExpression { BinaryExpressionType: BooleanBinaryExpressionType.Or } or =>
            FlattenOr(or.FirstExpression).Concat(FlattenOr(or.SecondExpression)),
        BooleanParenthesisExpression parenthesis => FlattenOr(parenthesis.Expression),
        _ => [expression],
    };

    public static string AliasOf(NamedTableReference reference) => reference.Alias?.Value ?? reference.SchemaObject.BaseIdentifier.Value;

    public OrAcrossColumnsFinding? Analyze(OrSite site)
    {
        var arms = FlattenOr(site.Or).Select(ArmOptionsOf).ToList();
        if (arms.Count < 2 || arms.Any(options => options.Count == 0))
        {
            return null;
        }

        foreach (var candidate in site.Candidates)
        {
            if (Evaluate(site, arms, candidate) is { } finding)
            {
                return finding;
            }
        }

        return null;
    }

    private OrAcrossColumnsFinding? Evaluate(OrSite site, IReadOnlyList<IReadOnlyList<ArmOption>> arms, NamedTableReference candidate)
    {
        var alias = AliasOf(candidate);
        if (PlainBaseTable(candidate, alias, site) is not { } table)
        {
            return null;
        }

        var resolved = new List<ResolvedArm>();
        foreach (var options in arms)
        {
            if (ResolveArm(options, alias, table, site) is not { } arm)
            {
                return null;
            }

            resolved.Add(arm);
        }

        var columns = resolved.Select(a => a.Column).Distinct(catalog.IdentifierComparer).ToList();
        if (columns.Count < 2 || !resolved.Exists(a => a.ReadsOuter) || BlockedBySibling(site, alias, table) || OtherTableMightSeek(site, resolved))
        {
            return null;
        }

        return new OrAcrossColumnsFinding(site.Form, table.QualifiedName, alias, ReferenceText(candidate), columns, sourcePath, site.Or.StartLine, site.Or.StartColumn);
    }

    private static string ReferenceText(NamedTableReference reference)
    {
        var tokens = reference.ScriptTokenStream;
        var last = reference.Alias?.LastTokenIndex ?? reference.SchemaObject.LastTokenIndex;
        return tokens is null || reference.FirstTokenIndex < 0 || last < reference.FirstTokenIndex
            ? string.Empty
            : string.Concat(Enumerable.Range(reference.FirstTokenIndex, last - reference.FirstTokenIndex + 1).Select(i => tokens[i].Text));
    }

    private CatalogTable? PlainBaseTable(NamedTableReference candidate, string alias, OrSite site)
    {
        if (candidate.TemporalClause is not null
            || candidate.TableSampleClause is not null
            || candidate.SchemaObject.ServerIdentifier is not null
            || candidate.TableHints.Any(h => h.HintKind is TableHintKind.ForceSeek or TableHintKind.ForceScan or TableHintKind.Index)
            || (candidate.SchemaObject.SchemaIdentifier is null && site.Walker.CurrentCteRelations().ContainsKey(candidate.SchemaObject.BaseIdentifier.Value))
            || !site.Chain[0].ByAlias.TryGetValue(alias, out var entry)
            || entry.IsViewLayer
            || entry.Relation.QualifiedName is not { } name)
        {
            return null;
        }

        return catalog.Find(name, site.Walker.CurrentProcScope) is { Kind: CatalogTableKind.Table, IsMemoryOptimized: false } table ? table : null;
    }

    private ResolvedArm? ResolveArm(IReadOnlyList<ArmOption> options, string alias, CatalogTable table, OrSite site)
    {
        var own = options.Where(o => BindsTo(o.Subject, alias, site.Chain)).ToList();
        if (own.Count != 1
            || table.FindColumn(own[0].Subject.MultiPartIdentifier.Identifiers[^1].Value, catalog.IdentifierComparer) is not { Type: { } columnType } column
            || table.FindIndexedColumn(column.Name, catalog.IdentifierComparer) is null)
        {
            return null;
        }

        var readsOuter = false;
        foreach (var operand in own[0].Operands)
        {
            if (OperandReads(operand, alias, site) is not { } outer || !IsSeekable(columnType, operand, own[0].Operator, site.Chain))
            {
                return null;
            }

            readsOuter |= outer;
        }

        return new ResolvedArm(column.Name, readsOuter, SourceOf(own[0], site.Chain));
    }

    private SourceColumn? SourceOf(ArmOption option, ScopeChain chain) =>
        option is { Operator: "=", Operands: [var operand] }
        && BareColumn(operand).FirstOrDefault() is { } column
        && Bind(column, chain) is { } binding
            ? new SourceColumn(binding, column.MultiPartIdentifier.Identifiers[^1].Value)
            : null;

    private bool OtherTableMightSeek(OrSite site, IReadOnlyList<ResolvedArm> arms)
    {
        if (arms[0].Source is not { } source || arms.Any(a => !SameSource(a.Source, source)))
        {
            return false;
        }

        var level = source.Binding.Level;
        if (!site.Chain[level].ByAlias.TryGetValue(source.Binding.Alias, out var entry)
            || entry.IsViewLayer
            || entry.Relation.QualifiedName is not { } name
            || catalog.Find(name, site.Walker.CurrentProcScope) is not { } table)
        {
            return true;
        }

        return table.FindIndexedColumn(source.Column, catalog.IdentifierComparer) is not null;
    }

    private bool SameSource(SourceColumn? candidate, SourceColumn source) =>
        candidate is not null
        && candidate.Binding.Level == source.Binding.Level
        && catalog.IdentifierComparer.Equals(candidate.Binding.Alias, source.Binding.Alias)
        && catalog.IdentifierComparer.Equals(candidate.Column, source.Column);

    private bool? OperandReads(ScalarExpression operand, string alias, OrSite site)
    {
        var references = new ColumnAliasHelpers.RawColumnReferenceCollector();
        operand.Accept(references);
        if (ContainsSubquery(operand))
        {
            return null;
        }

        var readsOuter = false;
        foreach (var reference in references.References)
        {
            if (Bind(reference, site.Chain) is not { } binding || BindsTo(binding, alias) || !IsOuterLevel(binding, site.Form))
            {
                return null;
            }

            readsOuter = true;
        }

        return readsOuter;
    }

    private bool IsSeekable(SqlType columnType, ScalarExpression operand, string operatorText, ScopeChain chain)
    {
        var type = ScalarExpressionResolver.ResolveScalarType(
            operand, chain, sourcePath, new ScalarExpressionResolver.ScalarTypeContext(Ledger: null, catalog.TypeAliases, catalog, variables));
        return VerdictClassifier.ClassifyWithReason(
            columnType, type, otherIsLiteral: operand is Literal, operatorText, otherIsColumn: operand is ColumnReferenceExpression).Verdict
            is Verdict.SeekPreserved or Verdict.RangeSeek;
    }

    private static bool IsOuterLevel(Binding binding, OrAcrossColumnsForm form) =>
        form == OrAcrossColumnsForm.JoinOn ? binding.Level == 0 : binding.Level > 0;

    private bool BlockedBySibling(OrSite site, string alias, CatalogTable table)
    {
        foreach (var sibling in site.Siblings)
        {
            var references = new ColumnAliasHelpers.RawColumnReferenceCollector();
            sibling.Accept(references);
            var bound = references.References.Select(r => (Reference: r, Binding: Bind(r, site.Chain))).ToList();
            var own = bound.Where(b => b.Binding is not null && BindsTo(b.Binding, alias)).ToList();
            if (own.Exists(b => table.FindIndexedColumn(b.Reference.MultiPartIdentifier.Identifiers[^1].Value, catalog.IdentifierComparer) is not null)
                || JoinsToAnotherSource(sibling, alias, site.Chain))
            {
                return true;
            }
        }

        return false;
    }

    private bool JoinsToAnotherSource(BooleanExpression sibling, string alias, ScopeChain chain) =>
        sibling is BooleanComparisonExpression comparison
        && (SideRelation(comparison.FirstExpression, alias, chain) is (true, _) && SideRelation(comparison.SecondExpression, alias, chain) is (_, true)
            || SideRelation(comparison.SecondExpression, alias, chain) is (true, _) && SideRelation(comparison.FirstExpression, alias, chain) is (_, true));

    private (bool Own, bool Foreign) SideRelation(ScalarExpression side, string alias, ScopeChain chain)
    {
        var references = new ColumnAliasHelpers.RawColumnReferenceCollector();
        side.Accept(references);
        var bindings = references.References.Select(r => Bind(r, chain)).ToList();
        return (bindings.Exists(b => b is not null && BindsTo(b, alias)), bindings.Exists(b => b is null || !BindsTo(b, alias)));
    }

    private IReadOnlyList<ArmOption> ArmOptionsOf(BooleanExpression arm) => arm switch
    {
        BooleanComparisonExpression comparison when ComparisonOperator(comparison.ComparisonType) is { } op =>
        [
            .. BareColumn(comparison.FirstExpression).Select(c => new ArmOption(c, [comparison.SecondExpression], op)),
            .. BareColumn(comparison.SecondExpression).Select(c => new ArmOption(c, [comparison.FirstExpression], op)),
        ],
        BooleanTernaryExpression { TernaryExpressionType: BooleanTernaryExpressionType.Between } between =>
            [.. BareColumn(between.FirstExpression).Select(c => new ArmOption(c, [between.SecondExpression, between.ThirdExpression], ">="))],
        InPredicate { NotDefined: false, Subquery: null, Values.Count: > 0 } inPredicate =>
            [.. BareColumn(inPredicate.Expression).Select(c => new ArmOption(c, [.. inPredicate.Values], "IN"))],
        _ => [],
    };

    private static IEnumerable<ColumnReferenceExpression> BareColumn(ScalarExpression expression)
    {
        while (expression is ParenthesisExpression parenthesis)
        {
            expression = parenthesis.Expression;
        }

        if (expression is ColumnReferenceExpression { ColumnType: ColumnType.Regular, Collation: null } column)
        {
            yield return column;
        }
    }

    private static string? ComparisonOperator(BooleanComparisonType type) => type switch
    {
        BooleanComparisonType.Equals => "=",
        BooleanComparisonType.LessThan => "<",
        BooleanComparisonType.GreaterThan => ">",
        BooleanComparisonType.LessThanOrEqualTo => "<=",
        BooleanComparisonType.GreaterThanOrEqualTo => ">=",
        _ => null,
    };

    private static bool ContainsSubquery(ScalarExpression expression)
    {
        var finder = new SubqueryFinder();
        expression.Accept(finder);
        return finder.Found;
    }

    private bool BindsTo(ColumnReferenceExpression column, string alias, ScopeChain chain) =>
        Bind(column, chain) is { } binding && BindsTo(binding, alias);

    private bool BindsTo(Binding binding, string alias) => binding.Level == 0 && catalog.IdentifierComparer.Equals(binding.Alias, alias);

    private Binding? Bind(ColumnReferenceExpression column, ScopeChain chain)
    {
        for (var level = 0; level < chain.Count; level++)
        {
            var visible = level == 0 ? chain : [.. chain.Skip(level)];
            if (_columns.NameParts(column, visible) is { Alias.Length: > 0 } parts
                && chain[level].ByAlias.TryGetValue(parts.Alias, out var entry)
                && entry.Relation.FindColumn(parts.Column, catalog.IdentifierComparer) is not null)
            {
                return new Binding(level, parts.Alias);
            }
        }

        return null;
    }

    private sealed class SubqueryFinder : TSqlFragmentVisitor
    {
        public bool Found { get; private set; }

        public override void ExplicitVisit(ScalarSubquery node) => Found = true;
    }
}
