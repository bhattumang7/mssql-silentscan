using Microsoft.SqlServer.TransactSql.ScriptDom;

namespace SilentScan.Core.Predicates;

internal static class DynamicSqlAutoParameterizationGuard
{
    public static bool IsProvablyNotAutoParameterized(TSqlFragment root, int offset)
    {
        if (ForcedParameterizationPosition.EnclosingStatement(root, offset) is not { } statement
            || ForcedParameterizationPosition.IsRecompiled(statement))
        {
            return false;
        }

        var evidence = new IneligibilityVisitor();
        statement.Accept(evidence);
        return evidence.Ineligible;
    }

    public static bool IsProvablyNotSimpleParameterized(TSqlFragment statement)
    {
        ArgumentNullException.ThrowIfNull(statement);

        var evidence = new IneligibilityVisitor();
        statement.Accept(evidence);
        return evidence.Found;
    }

    private sealed class IneligibilityVisitor : TSqlFragmentVisitor
    {
        private bool sawInequality;

        private bool sawEquality;

        public bool Found { get; private set; }

        public bool Ineligible => Found || (sawInequality && !sawEquality);

        public override void Visit(JoinTableReference node) => Found = true;

        public override void Visit(ScalarSubquery node) => Found = true;

        public override void Visit(QueryDerivedTable node) => Found = true;

        public override void Visit(ExistsPredicate node) => Found = true;

        public override void Visit(InPredicate node)
        {
            if (node.Subquery is not null || node.Values.Count != 1)
            {
                Found = true;
            }
            else if (node.NotDefined)
            {
                sawInequality = true;
            }
            else
            {
                sawEquality = true;
            }
        }

        public override void Visit(LikePredicate node) => Found = true;

        public override void Visit(BooleanBinaryExpression node)
        {
            if (node.BinaryExpressionType == BooleanBinaryExpressionType.Or)
            {
                Found = true;
            }
        }

        public override void Visit(BooleanComparisonExpression node)
        {
            if (node.ComparisonType is BooleanComparisonType.NotEqualToBrackets or BooleanComparisonType.NotEqualToExclamation)
            {
                sawInequality = true;
            }
            else if (node.ComparisonType == BooleanComparisonType.Equals)
            {
                sawEquality = true;
            }
        }

        public override void Visit(GroupByClause node) => Found = true;

        public override void Visit(HavingClause node) => Found = true;

        public override void Visit(TopRowFilter node) => Found = true;

        public override void Visit(BinaryQueryExpression node) => Found = true;

        public override void Visit(OptimizerHint node) => Found = true;

        public override void Visit(OverClause node) => Found = true;

        public override void Visit(MergeStatement node) => Found = true;

        public override void Visit(OutputClause node) => Found = true;

        public override void Visit(OutputIntoClause node) => Found = true;

        public override void Visit(WithCtesAndXmlNamespaces node)
        {
            if (node.CommonTableExpressions.Count > 0)
            {
                Found = true;
            }
        }

        public override void Visit(QuerySpecification node)
        {
            if (node.UniqueRowFilter == UniqueRowFilter.Distinct || node.FromClause?.TableReferences.Count > 1)
            {
                Found = true;
            }
        }

        public override void Visit(FunctionCall node)
        {
            if (string.Equals(node.FunctionName.Value, "JSON_VALUE", StringComparison.OrdinalIgnoreCase))
            {
                Found = true;
            }
        }

        public override void Visit(ExecuteInsertSource node) => Found = true;

        public override void Visit(DeclareCursorStatement node) => Found = true;

        public override void Visit(BulkInsertStatement node) => Found = true;
    }
}
