namespace SilentScan.Core.Optimizer.Ir;

public sealed class CreateTableConstraintHost(DdlStatementBinder binder, IndexConstraintCompilation indexes, DefaultConstraintCheck defaults)
    : ITableConstraintHost
{
    private readonly List<(PendingConstraintAction Action, PendingConstraint Constraint)> appended = [];

    public IReadOnlyList<(PendingConstraintAction Action, PendingConstraint Constraint)> Appended => appended;

    public bool HasCheckConstraint { get; private set; }

    public CompiledIndexConstraint CompileIndexConstraint(PendingConstraint constraint) => indexes.Compile(constraint);

    public void Append(PendingConstraintAction action, PendingConstraint constraint)
    {
        if (action == PendingConstraintAction.Default)
        {
            defaults.Check(constraint);
        }

        appended.Add((action, constraint));
    }

    public void MarkStatementHasCheckConstraint() => HasCheckConstraint = true;

    public void Print(EngineError message) => binder.Report(message);

    public void ValidatePeriodWithoutOverlaps(PendingConstraint constraint) =>
        throw DdlStatementBinder.NotPorted("PeriodWithoutOverlaps");

    public void CompileRebuildInfo(PendingConstraint constraint) => throw DdlStatementBinder.NotPorted("RebuildInfo");

    public object? BindDataCompression(PendingConstraint constraint) => throw DdlStatementBinder.NotPorted("DataCompressionBinding");

    public object? BindXmlCompression(PendingConstraint constraint) => throw DdlStatementBinder.NotPorted("XmlCompressionBinding");

    public bool BindAlterIndex(PendingConstraint constraint) => throw DdlStatementBinder.NotPorted("AlterIndexBinding");

    public void CompileAlterIndex() => throw DdlStatementBinder.NotPorted("AlterIndexCompilation");

    public void LookupColumnName(string name) => throw DdlStatementBinder.NotPorted("HekatonKeyColumnName");

    public void ValidateHekatonConstraint(PendingConstraint constraint, bool hasExistingRelation) =>
        throw DdlStatementBinder.NotPorted("HekatonConstraintCheck");

    public void CreateUniqueGraphIndex() => throw DdlStatementBinder.NotPorted("GraphIndexCreation");

    public bool CompressionCompatible(object dataCompression) => throw DdlStatementBinder.NotPorted("CompressionCompatibility");
}
