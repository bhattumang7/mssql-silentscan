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

        var definitions = new Dictionary<ScalarOp, Definition>();
        foreach (var get in Gets(bound.Root))
        {
            CollectDefinitions(get, bound.ColRefs, definitions);
        }

        if (definitions.Count == 0)
        {
            return bound.Root;
        }

        var fate = PredicateLiteralParameterization.Decide(statement, catalog, moduleName);
        var forced = moduleName is null && catalog.IsParameterizationForced;
        var hinted = statement is not SelectStatement { OptimizerHints.Count: 0 };
        return new Rewriter(definitions, fate, forced, forced && !hinted, bound.ColRefs).Visit(bound.Root);
    }

    private readonly record struct Definition(ColRefId Column, bool HasLiteral, bool KeptUnderForced, bool ParameterizedUnderForced);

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

    private static void CollectDefinitions(RelGet get, ColRefTable colRefs, Dictionary<ScalarOp, Definition> definitions)
    {
        var bindings = get.ColumnBindings.ToDictionary(
            static binding => binding.ColumnName,
            static binding => binding.ColRef,
            StringComparer.OrdinalIgnoreCase);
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

            definitions.TryAdd(
                Canonical(expression),
                new Definition(
                    id,
                    Nodes(expression).OfType<ScaConst>().Any(),
                    LiteralsSitInArithmetic(expression),
                    IsParameterizedWhenForced(expression)));
        }
    }

    private static bool IsParameterizedWhenForced(ScalarOp node) => node switch
    {
        ScaCase => true,
        ScaIntrinsic intrinsic => Named(intrinsic, "IIF"),
        ScaArithmetic arithmetic => arithmetic.Operator == "BitwiseAnd",
        _ => false,
    };

    private static bool LiteralsSitInArithmetic(ScalarOp node) => node switch
    {
        ScaConst => false,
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

    private static IEnumerable<ScalarOp> Operands(ScalarOp node) => node switch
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

    private static ScalarOp MapOperands(ScalarOp node, Func<ScalarOp, ScalarOp> map) => node switch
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
        ScaIntrinsic intrinsic => intrinsic with { FunctionName = intrinsic.FunctionName.ToUpperInvariant(), RejectsNullArguments = false },
        ScaCollate collate => collate with { CollationName = collate.CollationName.ToUpperInvariant() },
        var other => other,
    };

    private static bool Named(ScaIntrinsic intrinsic, string name) =>
        intrinsic.FunctionName.Equals(name, StringComparison.OrdinalIgnoreCase);

    private sealed class Rewriter(Dictionary<ScalarOp, Definition> definitions, PredicateLiteralFate fate, bool forced, bool forcedUnhinted, ColRefTable colRefs)
    {
        public RelOp Visit(RelOp op) => op switch
        {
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
                if (!definition.HasLiteral || fate == PredicateLiteralFate.Kept || (forced && definition.KeptUnderForced))
                {
                    return new ScaColRef(definition.Column);
                }

                colRefs.SearchDeclined |= fate == PredicateLiteralFate.Unknown && !(forcedUnhinted && definition.ParameterizedUnderForced);
            }

            return MapOperands(node, Predicate);
        }

        private ScalarOp Listed(ScalarOp node) =>
            definitions.TryGetValue(Canonical(node), out var definition)
                ? new ScaColRef(definition.Column)
                : MapOperands(node, Listed);
    }
}
