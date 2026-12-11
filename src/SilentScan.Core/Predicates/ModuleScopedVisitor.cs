using Microsoft.SqlServer.TransactSql.ScriptDom;
using SilentScan.Core.Common;

namespace SilentScan.Core.Predicates;

internal abstract class ModuleScopedVisitor(string? initialModuleName = null) : TSqlFragmentVisitor
{
    protected string? CurrentModuleName { get; private set; } = initialModuleName;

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

    private void VisitModule(SchemaObjectName? name, Action visitChildren)
    {
        var previous = CurrentModuleName;
        CurrentModuleName = name is null ? null : SchemaObjectNameHelper.Qualify(name);
        try
        {
            visitChildren();
        }
        finally
        {
            CurrentModuleName = previous;
        }
    }
}
