namespace SilentScan.Core.Optimizer.Ir;

public enum ConstraintKind
{
    PrimaryKey = 1,
    Unique = 2,
    ForeignKey = 3,
    Check = 4,
    Default = 5,
    Nullability = 6,
    RowGuid = 7,
    Identity = 8,
    Index = 9,
}

public abstract class TableDefinitionNode;

public sealed class ColumnDefinitionNode(string name, bool computed) : TableDefinitionNode
{
    public string Name { get; } = name;

    public bool Computed { get; } = computed;

    public bool DeclaredNullable { get; set; }
}

public sealed class ConstraintDefinitionNode(ConstraintKind kind) : TableDefinitionNode
{
    public ConstraintKind Kind { get; } = kind;

    public string Name { get; init; } = string.Empty;

    public string IndexName { get; init; } = string.Empty;

    public bool ColumnLevel { get; init; }

    public bool Clustered { get; init; }

    public bool Nonclustered { get; init; }

    public bool IgnoreDuplicateKey { get; init; }

    public bool Columnstore { get; init; }

    public bool Hash { get; init; }

    public string? TargetColumn { get; set; }

    public Microsoft.SqlServer.TransactSql.ScriptDom.ScalarExpression? DefaultExpression { get; init; }

    public bool NotNull { get; init; }

    public List<string>? KeyColumns { get; set; }

    public List<string>? ReferencingColumns { get; init; }

    public List<string>? ReferencedColumns { get; init; }
}
