namespace SilentScan.Core.Optimizer.Ir;

public readonly record struct TableHintClauseError(int Number, int Severity, int State, string Hint, string PresentIn, string ObjectName, string MissingFrom);

public static class TableHintClauseCheck
{
    public const int HintNotInBothClauses = 8722;

    public const string TableClause = "WITH";

    public const string OptionClause = "TABLE HINT";

    private const int ErrorSeverity = 16;

    private const int ErrorState = 1;

    private const ulong ComparedFlagBits = 0xFFFFFFFF9BFFFFFF;

    private static readonly (string Name, ulong Mask)[] Hints =
    [
        ("nolock", 0x40),
        ("readuncommitted", 0x100000),
        ("updlock", 0x20),
        ("repeatableread", 0x2),
        ("serializable", 0x100),
        ("snapshot", 0x80),
        ("readcommitted", 0x200),
        ("readcommittedlock", 0x800000),
        ("tablock", 0x8),
        ("tablockx", 0x10),
        ("paglock", 0x4),
        ("rowlock", 0x1),
        ("nowait", 0x400),
        ("readpast", 0x800),
        ("xlock", 0x1000),
        ("noexpand", 0x4000),
        ("ignore_constraints", 0x200000),
        ("ignore_triggers", 0x400000),
        ("keepidentity", 0x2000000),
        ("keepdefaults", 0x1000000),
        ("forceseek", 0x4000000),
        ("forcescan", 0x40000000),
        ("holdlock", 0x80000000),
        ("dmlsource", 0x100000000),
        ("skiptuplemover", 0x200000000),
        ("sharedexecution", 0x400000000),
        ("redistribute_prefix", 0x800000000),
        ("broadcast", 0x1000000000),
    ];

    public static IReadOnlyList<TableHintClauseError> Check(ulong tableClauseFlags, ulong optionClauseFlags, string objectName)
    {
        var onlyTable = ~optionClauseFlags & tableClauseFlags;
        var onlyOption = ~tableClauseFlags & optionClauseFlags;
        var errors = new List<TableHintClauseError>();
        foreach (var (name, mask) in Hints)
        {
            if ((mask & ComparedFlagBits) == 0)
            {
                continue;
            }

            if ((onlyTable & mask) != 0)
            {
                errors.Add(new TableHintClauseError(HintNotInBothClauses, ErrorSeverity, ErrorState, name, TableClause, objectName, OptionClause));
            }

            if ((onlyOption & mask) != 0)
            {
                errors.Add(new TableHintClauseError(HintNotInBothClauses, ErrorSeverity, ErrorState, name, OptionClause, objectName, TableClause));
            }
        }

        return errors;
    }
}
