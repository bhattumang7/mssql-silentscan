using Microsoft.SqlServer.TransactSql.ScriptDom;

namespace SilentScan.Core.Predicates;

internal static class ForcedParameterizationPosition
{
    public static TSqlStatement? EnclosingStatement(TSqlFragment root, int offset)
    {
        var finder = new EnclosingStatementFinder(offset);
        root.Accept(finder);
        return finder.Best;
    }

    public static bool IsRecompiled(TSqlStatement statement) =>
        statement is StatementWithCtesAndXmlNamespaces { OptimizerHints: { } hints }
        && hints.Any(h => h.HintKind == OptimizerHintKind.Recompile);

    private const int MaximumForcedParameters = 2097;

    public static bool IsIgnoredByForced(TSqlStatement statement) => UsesVariables(statement) || HasTooManyLiterals(statement);

    private static bool HasTooManyLiterals(TSqlStatement statement)
    {
        var visitor = new ConstantCounter();
        statement.Accept(visitor);
        return visitor.Count > MaximumForcedParameters;
    }

    private static bool UsesVariables(TSqlStatement statement)
    {
        var visitor = new VariableUseVisitor();
        statement.Accept(visitor);
        return visitor.Found;
    }

    private sealed class EnclosingStatementFinder(int offset) : TSqlFragmentVisitor
    {
        public TSqlStatement? Best { get; private set; }

        public override void Visit(TSqlStatement node)
        {
            if (node.StartOffset <= offset && offset < node.StartOffset + node.FragmentLength
                && (Best is null || node.FragmentLength < Best.FragmentLength))
            {
                Best = node;
            }
        }
    }

    private sealed class ConstantCounter : TSqlFragmentVisitor
    {
        public int Count { get; private set; }

        public override void Visit(Literal node)
        {
            if (node is IntegerLiteral or NumericLiteral or RealLiteral or StringLiteral or BinaryLiteral or MoneyLiteral)
            {
                Count++;
            }
        }

        public override void Visit(ColumnReferenceExpression node)
        {
            if (node.MultiPartIdentifier?.Identifiers is [var name] && name.Value.StartsWith("__silentscan_sym_", StringComparison.OrdinalIgnoreCase))
            {
                Count++;
            }
        }
    }

    private sealed class VariableUseVisitor : TSqlFragmentVisitor
    {
        public bool Found { get; private set; }

        public override void Visit(VariableReference node) => Found = true;

        public override void Visit(VariableTableReference node) => Found = true;
    }
}
