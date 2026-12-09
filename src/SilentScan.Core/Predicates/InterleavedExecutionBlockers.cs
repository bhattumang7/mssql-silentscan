using Microsoft.SqlServer.TransactSql.ScriptDom;
using SilentScan.Core.Catalog;
using SilentScan.Core.Common;

namespace SilentScan.Core.Predicates;

internal sealed class InterleavedExecutionBlockers(
    HashSet<FromClause> blocked,
    HashSet<FromClause> unknownLevel,
    OptimizerEnvironment environment) : TSqlFragmentVisitor
{
    private const int InterleavedExecutionCompatibilityLevel = 140;

    private const string DisableInterleavedExecutionTraceFlag = "11005";

    private string? _moduleName;

    public override void ExplicitVisit(CreateProcedureStatement node) => VisitModule(node.ProcedureReference.Name, () => node.AcceptChildren(this));

    public override void ExplicitVisit(AlterProcedureStatement node) => VisitModule(node.ProcedureReference.Name, () => node.AcceptChildren(this));

    public override void ExplicitVisit(CreateOrAlterProcedureStatement node) => VisitModule(node.ProcedureReference.Name, () => node.AcceptChildren(this));

    public override void ExplicitVisit(CreateFunctionStatement node) => VisitModule(node.Name, () => node.AcceptChildren(this));

    public override void ExplicitVisit(AlterFunctionStatement node) => VisitModule(node.Name, () => node.AcceptChildren(this));

    public override void ExplicitVisit(CreateOrAlterFunctionStatement node) => VisitModule(node.Name, () => node.AcceptChildren(this));

    public override void ExplicitVisit(CreateViewStatement node) => VisitModule(node.SchemaObjectName, () => node.AcceptChildren(this));

    public override void ExplicitVisit(AlterViewStatement node) => VisitModule(node.SchemaObjectName, () => node.AcceptChildren(this));

    public override void ExplicitVisit(CreateOrAlterViewStatement node) => VisitModule(node.SchemaObjectName, () => node.AcceptChildren(this));

    public override void ExplicitVisit(CreateTriggerStatement node) => VisitModule(node.Name, () => node.AcceptChildren(this));

    public override void ExplicitVisit(AlterTriggerStatement node) => VisitModule(node.Name, () => node.AcceptChildren(this));

    public override void ExplicitVisit(CreateOrAlterTriggerStatement node) => VisitModule(node.Name, () => node.AcceptChildren(this));

    public override void Visit(InsertStatement node) => Block(node);

    public override void Visit(UpdateStatement node) => Block(node);

    public override void Visit(DeleteStatement node) => Block(node);

    public override void Visit(MergeStatement node) => Block(node);

    public override void Visit(DeclareCursorStatement node) => Block(node);

    public override void Visit(IfStatement node) => Block(node.Predicate);

    public override void Visit(WhileStatement node) => Block(node.Predicate);

    public override void Visit(SelectStatement node)
    {
        var model = environment.ForStatement(node, node.OptimizerHints, _moduleName);
        if (node.Into is not null
            || model.TraceFlagActive(11005) == Knowledge.Yes
            || model.EffectiveHints.Any(DisablesInterleavedExecution)
            || model.OptimizerLevelAtLeast(InterleavedExecutionCompatibilityLevel) == Knowledge.No)
        {
            Block(node);
        }
        else if (model.OptimizerLevelAtLeast(InterleavedExecutionCompatibilityLevel) == Knowledge.Unknown)
        {
            MarkUnknown(node);
        }
    }

    private void VisitModule(SchemaObjectName? name, Action visitChildren)
    {
        var previous = _moduleName;
        _moduleName = name is null ? null : SchemaObjectNameHelper.Qualify(name);
        try
        {
            visitChildren();
        }
        finally
        {
            _moduleName = previous;
        }
    }

    private static bool DisablesInterleavedExecution(OptimizerHint hint) => hint switch
    {
        UseHintList list => list.Hints.Any(value => DisablesInterleavedExecution(value.Value)),
        LiteralOptimizerHint { HintKind: OptimizerHintKind.QueryTraceOn, Value.Value: DisableInterleavedExecutionTraceFlag } => true,
        _ => false,
    };

    private static bool DisablesInterleavedExecution(string hint) =>
        string.Equals(hint, "DISABLE_INTERLEAVED_EXECUTION_TVF", StringComparison.OrdinalIgnoreCase)
        || string.Equals(hint, "DISABLE_PARAMETER_SNIFFING", StringComparison.OrdinalIgnoreCase);

    private void Block(TSqlFragment fragment) => fragment.Accept(new FromClauseCollector(blocked));

    private void MarkUnknown(TSqlFragment fragment) => fragment.Accept(new FromClauseCollector(unknownLevel));

    private sealed class FromClauseCollector(HashSet<FromClause> target) : TSqlFragmentVisitor
    {
        public override void Visit(FromClause node) => target.Add(node);
    }
}
