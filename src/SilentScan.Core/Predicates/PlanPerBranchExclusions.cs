using Microsoft.SqlServer.TransactSql.ScriptDom;

namespace SilentScan.Core.Predicates;

internal sealed class PlanPerBranchExclusions(HashSet<QuerySpecification> excluded) : TSqlFragmentVisitor
{
    public override void Visit(SetVariableStatement node) => Exclude(node);

    public override void Visit(DeclareVariableStatement node) => Exclude(node);

    public override void Visit(DeclareCursorStatement node) => Exclude(node);

    public override void Visit(IfStatement node) => Exclude(node.Predicate);

    public override void Visit(WhileStatement node) => Exclude(node.Predicate);

    public override void Visit(InsertStatement node)
    {
        if (node.InsertSpecification.Target is VariableTableReference)
        {
            Exclude(node);
        }
    }

    public static bool TargetsTableVariable(UpdateStatement node) =>
        node.UpdateSpecification.Target is VariableTableReference
        || HasVariableTableReference(node.UpdateSpecification.FromClause)
        || HasVariableTableReference(node.UpdateSpecification.WhereClause);

    public static bool TargetsTableVariable(DeleteStatement node) =>
        node.DeleteSpecification.Target is VariableTableReference
        || HasVariableTableReference(node.DeleteSpecification.FromClause)
        || HasVariableTableReference(node.DeleteSpecification.WhereClause);

    public static bool TargetsTableVariable(MergeStatement node) =>
        node.MergeSpecification.Target is VariableTableReference
        || HasVariableTableReference(node.MergeSpecification.TableReference)
        || HasVariableTableReference(node.MergeSpecification.SearchCondition);

    public override void Visit(UpdateStatement node)
    {
        if (TargetsTableVariable(node))
        {
            Exclude(node);
        }
    }

    public override void Visit(DeleteStatement node)
    {
        if (TargetsTableVariable(node))
        {
            Exclude(node);
        }
    }

    private static bool HasVariableTableReference(TSqlFragment? fragment)
    {
        if (fragment is null)
        {
            return false;
        }

        var finder = new VariableTableFinder();
        fragment.Accept(finder);
        return finder.Found;
    }

    private sealed class VariableTableFinder : TSqlFragmentVisitor
    {
        public bool Found { get; private set; }

        public override void Visit(VariableTableReference node) => Found = true;
    }

    public override void Visit(SelectStatement node)
    {
        if (node.QueryExpression is QuerySpecification specification
            && specification.SelectElements.Any(element => element is SelectSetVariable))
        {
            Exclude(node);
        }
    }

    private void Exclude(TSqlFragment fragment) => fragment.Accept(new QueryCollector(excluded));

    private sealed class QueryCollector(HashSet<QuerySpecification> excluded) : TSqlFragmentVisitor
    {
        public override void Visit(QuerySpecification node) => excluded.Add(node);
    }
}
