namespace SilentScan.Core.Optimizer.Ir;

public static class DuplicateTableCheck
{
    public const int SameCorrelationName = 1011;

    public const int CorrelationNameCollides = 1012;

    public const int SameExposedName = 1013;

    public const int SourceOneRepeated = 5318;

    private const int SourceRaisingOwnError = 1;

    private const int ErrorSeverity = 16;

    private const int ViewKind = 7;

    private const byte FirstComparedBit = 8;

    private const byte SecondComparedBit = 4;

    private const byte EmptyBit = 4;

    private const int NotFound = 0;

    private const int Ambiguous = 1;

    private const int FoundByObject = 2;

    private const int FoundByName = 3;

    public static void CheckForDuplicates(ColumnNameSpace left, ColumnNameSpace right, int source, IEngineErrorSink errors)
    {
        ArgumentNullException.ThrowIfNull(left);
        ArgumentNullException.ThrowIfNull(right);
        foreach (var relation in Relations(right))
        {
            CheckDuplicateTables(left, relation, source, errors);
        }
    }

    private static IEnumerable<RelationNameSpace> Relations(ColumnNameSpace space) => space switch
    {
        JoinNameSpace join => Relations(join.Left).Concat(Relations(join.Right)),
        RelationNameSpace relation => [relation],
        _ => [],
    };

    private static void CheckDuplicateTables(ColumnNameSpace left, RelationNameSpace relation, int source, IEngineErrorSink errors)
    {
        var name = ExposedName(relation);
        if (name is null)
        {
            return;
        }

        var correlated = HasCorrelationName(relation);
        var (status, found) = LookupTable(left, new ColumnQualifier(0, 0, name, 0, 0, 0, 0));
        if (status != NotFound)
        {
            Raise(relation, found, source, errors);
        }

        if (correlated)
        {
            return;
        }

        if (name.Count > 1)
        {
            var last = new ObjectNameParts(null, null, null, name.ObjectName, 1);
            (status, found) = LookupTable(left, new ColumnQualifier(0, 0, last, 0, 0, 0, 0));
            if (status != NotFound)
            {
                Raise(relation, found, source, errors);
            }
        }

        var table = relation.Table ?? throw new NotSupportedException("duplicate check of a relation without a table");
        if (table.Kind != 0 && table.Kind != ViewKind)
        {
            return;
        }

        var identity = new ColumnQualifier(ColumnQualifier.ObjectIdKind, 0, null, table.IdentityDatabaseId, table.LogicalIdentityObjectId, 0, 0);
        (status, found) = LookupTable(left, identity);
        if (status == NotFound)
        {
            return;
        }

        var other = found ?? throw new NotSupportedException("duplicate check without a found relation");
        if (!HasCorrelationName(other))
        {
            var mine = table.AttributeByte219;
            var theirs = other.Table?.AttributeByte219 ?? 0;
            if (((mine ^ theirs) & (FirstComparedBit | SecondComparedBit)) != 0)
            {
                return;
            }
        }

        Raise(relation, other, source, errors);
    }

    private static bool HasCorrelationName(RelationNameSpace relation) => relation.Alias is not null || relation.Table?.ExposedName is not null;

    private static ObjectNameParts? ExposedName(RelationNameSpace relation) => relation.Alias ?? relation.Table?.GetExposedName();

    private static (int Status, RelationNameSpace? Found) LookupTable(ColumnNameSpace space, ColumnQualifier qualifier) =>
        LookupTable(space, relation => relation.MatchesPrefix(qualifier) ? (qualifier.Kind == 0 ? FoundByName : FoundByObject) : NotFound);

    internal static (int Status, RelationNameSpace? Found) LookupTable(ColumnNameSpace space, Func<RelationNameSpace, int> match)
    {
        if ((space.StateFlags & EmptyBit) != 0)
        {
            return (NotFound, null);
        }

        switch (space)
        {
            case JoinNameSpace join:
                var first = LookupTable(join.Left, match);
                if (first.Status == Ambiguous)
                {
                    return first;
                }

                var second = LookupTable(join.Right, match);
                if (second.Status == Ambiguous)
                {
                    return second;
                }

                if (first.Status >= FoundByObject && second.Status >= FoundByObject)
                {
                    return (Ambiguous, second.Found);
                }

                return first.Status > second.Status ? first : second;
            case RelationNameSpace relation:
                var status = match(relation);
                return status == NotFound ? (NotFound, null) : (status, relation);
            default:
                return (NotFound, null);
        }
    }

    private static void Raise(RelationNameSpace relation, RelationNameSpace? found, int source, IEngineErrorSink errors)
    {
        var other = found ?? throw new NotSupportedException("duplicate check without a found relation");
        if (source == SourceRaisingOwnError)
        {
            Stop(errors, SourceOneRepeated);
        }

        var name = Display(ExposedName(relation)!);
        var otherName = Display(ExposedName(other) ?? throw new NotSupportedException("duplicate check of an unnamed relation"));
        switch (HasCorrelationName(relation), HasCorrelationName(other))
        {
            case (true, true):
                Stop(errors, SameCorrelationName, name);
                break;
            case (true, false):
                Stop(errors, CorrelationNameCollides, name, otherName);
                break;
            case (false, true):
                Stop(errors, CorrelationNameCollides, otherName, name);
                break;
            default:
                Stop(errors, SameExposedName, name, otherName);
                break;
        }
    }

    private static string Display(ObjectNameParts name) =>
        string.IsNullOrEmpty(name.Schema) ? name.ObjectName ?? string.Empty : $"{name.Schema}.{name.ObjectName}";

    private static void Stop(IEngineErrorSink errors, int number, params object[] arguments)
    {
        errors.Report(new EngineError(number, ErrorSeverity, 1, arguments));
        throw new EngineErrorException(number);
    }
}
