using Microsoft.SqlServer.TransactSql.ScriptDom;
using SilentScan.Core.Catalog;
using SilentScan.Core.Common;

namespace SilentScan.Core.Predicates;

internal sealed class InterleavedExecutionBlockers(
    HashSet<FromClause> blocked,
    HashSet<FromClause> unknownLevel,
    OptimizerEnvironment environment) : ModuleScopedVisitor
{
    private const int InterleavedExecutionCompatibilityLevel = 140;

    public override void Visit(InsertStatement node) => Block(node);

    public override void Visit(UpdateStatement node) => Block(node);

    public override void Visit(DeleteStatement node) => Block(node);

    public override void Visit(MergeStatement node) => Block(node);

    public override void ExplicitVisit(CreateTriggerStatement node)
    {
        Block(node);
        base.ExplicitVisit(node);
    }

    public override void ExplicitVisit(AlterTriggerStatement node)
    {
        Block(node);
        base.ExplicitVisit(node);
    }

    public override void ExplicitVisit(CreateOrAlterTriggerStatement node)
    {
        Block(node);
        base.ExplicitVisit(node);
    }

    public override void Visit(DeclareCursorStatement node) => Block(node);

    public override void Visit(IfStatement node) => Block(node.Predicate);

    public override void Visit(WhileStatement node) => Block(node.Predicate);

    public override void Visit(SelectStatement node)
    {
        var model = environment.ForStatement(node, node.OptimizerHints, CurrentModuleName);
        if (node.Into is not null
            || model.PinTraceFlagActive(11005) == Knowledge.Yes
            || model.PinHintActive("DISABLE_INTERLEAVED_EXECUTION_TVF")
            || InterleavedExecutionGate.ParameterSniffingDisabledByStatement(model)
            || model.OptimizerLevelAtLeast(InterleavedExecutionCompatibilityLevel) == Knowledge.No)
        {
            Block(node);
        }
        else if (model.OptimizerLevelAtLeast(InterleavedExecutionCompatibilityLevel) == Knowledge.Unknown)
        {
            MarkUnknown(node);
        }
    }

    private void Block(TSqlFragment fragment) => fragment.Accept(new FromClauseCollector(blocked));

    private void MarkUnknown(TSqlFragment fragment) => fragment.Accept(new FromClauseCollector(unknownLevel));

    private sealed class FromClauseCollector(HashSet<FromClause> target) : TSqlFragmentVisitor
    {
        public override void Visit(FromClause node) => target.Add(node);
    }
}
