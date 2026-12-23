using Microsoft.SqlServer.TransactSql.ScriptDom;
using SilentScan.Core.Catalog;
using SilentScan.Core.Optimizer.Cardinality;
using SilentScan.Core.Optimizer.Ir;
using SilentScan.Core.Parsing;
using SilentScan.Core.TypeInference;

namespace SilentScan.Core.Optimizer.Algebrizer;

internal static class ComputedColumnMatching
{
    public static RelOp Apply(BoundQuery bound, TSqlStatement statement, DatabaseCatalog catalog, string? moduleName = null)
    {
        ArgumentNullException.ThrowIfNull(bound);
        ArgumentNullException.ThrowIfNull(statement);
        ArgumentNullException.ThrowIfNull(catalog);

        var root = IsNullFunctionFold.Apply(bound.Root, bound.ColRefs);
        var definitions = new Dictionary<ScalarOp, Definition>();
        var folded = new List<KeyValuePair<ScalarOp, Definition>>();
        foreach (var get in Gets(root))
        {
            CollectDefinitions(get, bound.ColRefs, definitions, folded);
        }

        foreach (var (expression, definition) in folded)
        {
            definitions.TryAdd(expression, definition);
        }

        if (definitions.Count == 0)
        {
            return root;
        }

        var fate = PredicateLiteralParameterization.Decide(statement, catalog, moduleName);
        var forced = moduleName is null && catalog.IsParameterizationForced;
        var hinted = statement is not SelectStatement { OptimizerHints.Count: 0 };
        var having = forced && statement is SelectStatement { QueryExpression: QuerySpecification { HavingClause: not null } };
        return new Rewriter(definitions, fate, forced, forced && !hinted, having, bound.ColRefs).Visit(root);
    }

    private readonly record struct Definition(ColRefId Column, bool HasLiteral, bool KeptUnderForced, bool ReadsJsonValue, bool FoldedForm);

    private static IEnumerable<RelGet> Gets(RelOp op) => op switch
    {
        RelGet get => [get],
        RelSelect select => Gets(select.Child),
        RelProject project => Gets(project.Child),
        RelJoin join => Gets(join.Left).Concat(Gets(join.Right)),
        RelGroupBy group => Gets(group.Child),
        RelSort sort => Gets(sort.Child),
        RelSequenceProject sequence => Gets(sequence.Child),
        RelTop top => Gets(top.Child),
        RelUnionAll union => Gets(union.Left).Concat(Gets(union.Right)),
        RelSpool spool => Gets(spool.Child),
        _ => [],
    };

    private static void CollectDefinitions(
        RelGet get,
        ColRefTable colRefs,
        Dictionary<ScalarOp, Definition> definitions,
        List<KeyValuePair<ScalarOp, Definition>> foldedDefinitions)
    {
        var bindings = get.ColumnBindings.ToDictionary(
            static binding => binding.ColumnName,
            static binding => binding.ColRef,
            StringComparer.OrdinalIgnoreCase);
        var notNull = ColRefSet.From(get.Table.Columns
            .Where(column => !column.IsNullable && bindings.ContainsKey(column.Name))
            .Select(column => bindings[column.Name]));
        foreach (var column in get.Table.Columns.Where(column => column.IsComputed && HasStatistics(get.Table, column.Name)))
        {
            if (!bindings.TryGetValue(column.Name, out var id)
                || Bind(column.ComputedDefinitionText, bindings, colRefs) is not { } expression
                || expression is ScaColRef
                || expression.UsedColRefs().IsEmpty
                || Nodes(expression).Any(static node => node is ScaUnsupported or ScaSubquery))
            {
                continue;
            }

            var definition = new Definition(
                id,
                HasLiteral(expression),
                LiteralsSitInArithmetic(expression),
                Nodes(expression).Any(static node => node is ScaIntrinsic intrinsic && Named(intrinsic, "JSON_VALUE")),
                FoldedForm: false);
            definitions.TryAdd(Canonical(expression), definition);
            var folded = IsNullFunctionFold.Fold(expression, () => notNull);
            if (!folded.Equals(expression) && folded is not ScaColRef && !folded.UsedColRefs().IsEmpty)
            {
                foldedDefinitions.Add(new(Canonical(folded), definition with { FoldedForm = true }));
            }
        }
    }

    private static bool HasLiteral(ScalarOp node) => node switch
    {
        ScaConst constant => DatePartOfKeyword(constant) is null,
        ScaArithmetic { IsUnary: true, Operator: "Subtract" } negation => HasLiteral(negation.Right),
        _ => Operands(node).Any(HasLiteral),
    };

    private static int? DatePartOfKeyword(ScaConst constant) =>
        constant is { Type: null, IsNull: false, Value: string keyword } ? DatePartKeywords.ValueOf(keyword) : null;

    private static bool LiteralsSitInArithmetic(ScalarOp node) => node switch
    {
        ScaConst constant => constant.IsNull || DatePartOfKeyword(constant) is not null,
        ScaIntrinsic intrinsic when Named(intrinsic, "GETCHECKSUM") || Named(intrinsic, "JSON_VALUE") => true,
        ScaArithmetic { Operator: "Add" or "Subtract" or "Multiply" or "Divide" or "Modulo" } arithmetic =>
            (IsConstantOnly(arithmetic.Left) || LiteralsSitInArithmetic(arithmetic.Left))
            && (IsConstantOnly(arithmetic.Right) || LiteralsSitInArithmetic(arithmetic.Right)),
        _ => Operands(node).All(LiteralsSitInArithmetic),
    };

    private static bool IsConstantOnly(ScalarOp node) =>
        node is ScaConst || (Operands(node).Any() && Operands(node).All(IsConstantOnly));

    private static bool HasStatistics(CatalogTable table, string column) =>
        table.Indexes.Any(index => !index.IsDisabled && index.KeyColumns.Contains(column, StringComparer.OrdinalIgnoreCase))
        || HistogramEvaluator.FindLeadingColumnStatistics(table, column) is not null;

    private static ScalarOp? Bind(string? definition, Dictionary<string, ColRefId> columns, ColRefTable colRefs)
    {
        if (definition is null
            || SqlScriptParser.ParseText("computed column", $"SELECT 1 WHERE ({definition}) IS NULL;")
                is not { Errors.Count: 0, Fragment: TSqlScript script }
            || script.Batches[0].Statements[0] is not SelectStatement { QueryExpression: QuerySpecification { WhereClause.SearchCondition: { } condition } })
        {
            return null;
        }

        return SqlAlgebrizer.BindStandaloneFilter(condition, columns, colRefs) is ScaIsNull test ? test.Child : null;
    }

    private static IEnumerable<ScalarOp> Nodes(ScalarOp node)
    {
        yield return node;
        foreach (var child in Operands(node).SelectMany(Nodes))
        {
            yield return child;
        }
    }

    internal static IEnumerable<ScalarOp> Operands(ScalarOp node) => node switch
    {
        ScaConvert c => [c.Child],
        ScaComp c => [c.Left, c.Right],
        ScaIsNull n => [n.Child],
        ScaLogical l => l.Children,
        ScaArithmetic a => [a.Left, a.Right],
        ScaIntrinsic i => i.Arguments,
        ScaCase c => c.Branches.SelectMany(static b => new[] { b.When, b.Then }).Concat(c.Else is null ? [] : [c.Else]),
        ScaCollate c => [c.Child],
        ScaInList l => new[] { l.Column }.Concat(l.Values),
        ScaLike l => [l.Column, l.Pattern],
        ScaBetween b => [b.Column, b.Low, b.High],
        _ => [],
    };

    internal static ScalarOp MapOperands(ScalarOp node, Func<ScalarOp, ScalarOp> map) => node switch
    {
        ScaConvert c => c with { Child = map(c.Child) },
        ScaComp c => c with { Left = map(c.Left), Right = map(c.Right) },
        ScaIsNull n => n with { Child = map(n.Child) },
        ScaLogical l => l with { Children = EquatableList.From(l.Children.Select(map)) },
        ScaArithmetic a => a with { Left = map(a.Left), Right = map(a.Right) },
        ScaIntrinsic i => i with { Arguments = EquatableList.From(i.Arguments.Select(map)) },
        ScaCase c => c with
        {
            Branches = EquatableList.From(c.Branches.Select(b => new ScaCaseBranch(map(b.When), map(b.Then)))),
            Else = c.Else is null ? null : map(c.Else),
        },
        ScaCollate c => c with { Child = map(c.Child) },
        ScaInList l => l with { Column = map(l.Column), Values = EquatableList.From(l.Values.Select(map)) },
        ScaLike l => l with { Column = map(l.Column), Pattern = map(l.Pattern) },
        ScaBetween b => b with { Column = map(b.Column), Low = map(b.Low), High = map(b.High) },
        ScaAggFunc { Argument: { } argument } aggregate => aggregate with { Argument = map(argument) },
        ScaSubquery { LeftExpr: { } left } subquery => subquery with { LeftExpr = map(left) },
        _ => node,
    };

    private static ScalarOp Canonical(ScalarOp node) => MapOperands(node, Canonical) switch
    {
        ScaIntrinsic { Arguments: [var test, var then, var otherwise] } choice when Named(choice, "IIF") =>
            new ScaCase(EquatableList.Of(new ScaCaseBranch(test, then)), otherwise),
        ScaIntrinsic { Arguments: [var text, var length] } left when Named(left, "LEFT") =>
            new ScaIntrinsic("SUBSTRING", EquatableList.Of(text, new ScaConst(1L, new SqlType(SqlTypeCategory.Int), false), length)),
        ScaIntrinsic { Arguments: [var text, ScaConst { Value: var start } first, var length] } part
            when Named(part, "SUBSTRING") && Convert.ToString(start, System.Globalization.CultureInfo.InvariantCulture) == "1" =>
            new ScaIntrinsic("SUBSTRING", EquatableList.Of(text, first with { Value = 1L }, length)),
        ScaConst constant when DatePartOfKeyword(constant) is { } part => constant with { Value = part },
        ScaIntrinsic { Arguments: [var date] } shorthand when ShorthandDatePart(shorthand) is { } part =>
            new ScaIntrinsic("DATEPART", EquatableList.Of<ScalarOp>(new ScaConst(part, null, false), date), RejectsNullArguments: false),
        ScaIntrinsic intrinsic => intrinsic with { FunctionName = intrinsic.FunctionName.ToUpperInvariant(), RejectsNullArguments = false },
        ScaCollate collate => collate with { CollationName = collate.CollationName.ToUpperInvariant() },
        var other => other,
    };

    private static int? ShorthandDatePart(ScaIntrinsic intrinsic) =>
        BuiltinRuleTable.Find(intrinsic.FunctionName, intrinsic.Arguments.Count) is { } entry
            ? DatePartKeywords.DatePartOfShorthand(entry.Id)
            : null;

    private static bool Named(ScaIntrinsic intrinsic, string name) =>
        intrinsic.FunctionName.Equals(name, StringComparison.OrdinalIgnoreCase);

    private sealed class Rewriter(
        Dictionary<ScalarOp, Definition> definitions,
        PredicateLiteralFate fate,
        bool forced,
        bool forcedUnhinted,
        bool havingKeepsLiterals,
        ColRefTable colRefs)
    {
        public RelOp Visit(RelOp op) => op switch
        {
            RelSelect { Child: RelGroupBy } select when havingKeepsLiterals => select with { Child = Visit(select.Child), Predicate = Listed(select.Predicate) },
            RelSelect select => select with { Child = Visit(select.Child), Predicate = Predicate(select.Predicate) },
            RelProject project => project with
            {
                Child = Visit(project.Child),
                Assignments = EquatableList.From(project.Assignments.Select(assignment => assignment with { Expression = Listed(assignment.Expression) })),
            },
            RelJoin join => join with
            {
                Left = Visit(join.Left),
                Right = Visit(join.Right),
                ResidualPredicate = join.ResidualPredicate is null ? null : Predicate(join.ResidualPredicate),
            },
            RelGroupBy group => group with { Child = Visit(group.Child) },
            RelSort sort => sort with { Child = Visit(sort.Child) },
            RelSequenceProject sequence => sequence with { Child = Visit(sequence.Child) },
            RelTop top => top with { Child = Visit(top.Child) },
            RelUnionAll union => union with { Left = Visit(union.Left), Right = Visit(union.Right) },
            RelSpool spool => spool with { Child = Visit(spool.Child) },
            _ => op,
        };

        private ScalarOp Predicate(ScalarOp node)
        {
            if (definitions.TryGetValue(Canonical(node), out var definition))
            {
                if (definition.FoldedForm)
                {
                    colRefs.SearchDeclined = true;
                }
                else if (!definition.HasLiteral || fate == PredicateLiteralFate.Kept || (forced && definition.KeptUnderForced))
                {
                    return new ScaColRef(definition.Column);
                }

                colRefs.SearchDeclined |= fate == PredicateLiteralFate.Unknown && (!forcedUnhinted || definition.ReadsJsonValue);
            }

            return forced && node is ScaLike like
                ? like with { Column = Predicate(like.Column), Pattern = Listed(like.Pattern) }
                : MapOperands(node, Predicate);
        }

        private ScalarOp Listed(ScalarOp node) =>
            definitions.TryGetValue(Canonical(node), out var definition) && !definition.FoldedForm
                ? new ScaColRef(definition.Column)
                : MapOperands(node, Listed);
    }
}
