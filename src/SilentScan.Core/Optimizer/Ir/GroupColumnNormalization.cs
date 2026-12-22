namespace SilentScan.Core.Optimizer.Ir;

public abstract class GroupColumnDirectory
{
    public abstract bool IsRegistered(ColRefId column);

    public abstract object? OwningTable(ColRefId column);
}

public sealed record ColumnEquivalences(IReadOnlyList<ColRefSet> Classes, ColRefSet ConstantColumns);

public sealed record GroupKeyGroup(IReadOnlyList<IReadOnlyList<ColRefId>> Keys, object? DeterminedTable);

public sealed record GroupKeys(IReadOnlySet<int> FullKeyGroups, IReadOnlyList<GroupKeyGroup> Groups)
{
    public bool HasFullKey => FullKeyGroups.Count > 0;
}

public readonly record struct ColumnNormalization(int Remaining, bool Replaced, bool Distinct);

public sealed class GroupColumnNormalization
{
    public const int CompactMode = 0;

    public const int DistinctMode = 1;

    public required GroupColumnDirectory Directory { get; init; }

    public required double MaximumRows { get; init; }

    public required double ConstantRowLimit { get; init; }

    public required ColRefSet OutputColumns { get; init; }

    public ColRefSet ConstantColumns { get; init; }

    public ColumnEquivalences? Equivalences { get; init; }

    public GroupKeys? Keys { get; init; }

    public bool IsOutput(ColRefId? column) => column is { } present && OutputColumns.Contains(present);

    public bool IsConstant(ColRefId? column)
    {
        if (ConstantRowLimit >= MaximumRows)
        {
            return true;
        }

        if (column is not { } present)
        {
            return false;
        }

        return ConstantColumns.Contains(present)
            || (Equivalences is { } equivalences && equivalences.ConstantColumns.Contains(present));
    }

    public ColRefId? Representative(ColRefId? column)
    {
        if (ClassOf(column) is not { } members)
        {
            return column;
        }

        foreach (var member in members.ToList())
        {
            if (Directory.IsRegistered(member))
            {
                return member;
            }
        }

        return column;
    }

    public bool IsFunctionallyDependent(object? table, ColRefId column)
    {
        if (table is null)
        {
            return true;
        }

        var owner = Directory.OwningTable(column);
        if (owner is null)
        {
            return false;
        }

        if (ReferenceEquals(owner, table))
        {
            return true;
        }

        if (ClassOf(column) is not { } members)
        {
            return false;
        }

        foreach (var member in members.ToList())
        {
            if (ReferenceEquals(Directory.OwningTable(member), table))
            {
                return true;
            }
        }

        return false;
    }

    public bool IsDistinct(IReadOnlyList<ColRefId>? columns)
    {
        if (MaximumRows == ConstantRowLimit)
        {
            return true;
        }

        if (Keys is null || !Keys.HasFullKey || columns is null || columns.Count == 0)
        {
            return false;
        }

        var copy = new ColRefId?[columns.Count];
        for (var i = 0; i < copy.Length; i++)
        {
            copy[i] = columns[i];
        }

        return Normalize(copy, DistinctMode).Distinct;
    }

    public ColumnNormalization Normalize(ColRefId?[] columns, int mode)
    {
        ArgumentNullException.ThrowIfNull(columns);

        var remaining = columns.Length;
        var replaced = RemoveHiddenAndDuplicates(columns, ref remaining);
        for (var i = 0; i < columns.Length; i++)
        {
            if (columns[i] is not null && IsConstant(columns[i]))
            {
                columns[i] = null;
                remaining--;
            }
        }

        if (Keys is null)
        {
            return new ColumnNormalization(remaining, replaced, false);
        }

        return ApplyKeys(Keys, columns, mode, remaining, replaced);
    }

    private ColRefSet? ClassOf(ColRefId? column)
    {
        if (Equivalences is null || column is not { } present)
        {
            return null;
        }

        foreach (var members in Equivalences.Classes)
        {
            if (members.Contains(present))
            {
                return members;
            }
        }

        return null;
    }

    private bool RemoveHiddenAndDuplicates(ColRefId?[] columns, ref int remaining)
    {
        var replaced = false;
        for (var i = 0; i < columns.Length; i++)
        {
            if (columns[i] is not null && !IsOutput(columns[i]))
            {
                columns[i] = null;
                remaining--;
                continue;
            }

            if (Equivalences is not null)
            {
                var representative = Representative(columns[i]);
                if (representative != columns[i])
                {
                    columns[i] = representative;
                    replaced = true;
                }
            }

            for (var earlier = 0; earlier < i; earlier++)
            {
                if (columns[earlier] == columns[i])
                {
                    columns[i] = null;
                    remaining--;
                    break;
                }
            }
        }

        return replaced;
    }

    private ColumnNormalization ApplyKeys(GroupKeys keys, ColRefId?[] columns, int mode, int remaining, bool replaced)
    {
        var hasFullKey = keys.HasFullKey;
        var unmatched = new HashSet<int>(keys.FullKeyGroups);
        var saved = hasFullKey ? (ColRefId?[])columns.Clone() : [];
        var covered = new HashSet<int>();
        var coveredLength = 0;
        for (var index = 0; index < keys.Groups.Count; index++)
        {
            var group = keys.Groups[index];
            if (ChooseKey(group, columns) is not { } chosen)
            {
                continue;
            }

            if (hasFullKey && keys.FullKeyGroups.Contains(index))
            {
                unmatched.Remove(index);
                covered.UnionWith(chosen.Positions);
                coveredLength = Math.Max(coveredLength, chosen.Length);
            }

            if (group.DeterminedTable is not null)
            {
                RemoveDependents(group.DeterminedTable, columns, mode, chosen, ref remaining);
            }
        }

        if (!hasFullKey || unmatched.Count != 0)
        {
            return new ColumnNormalization(remaining, replaced, false);
        }

        if (mode == CompactMode)
        {
            for (var i = coveredLength; i < columns.Length; i++)
            {
                if (columns[i] is not null)
                {
                    columns[i] = null;
                    remaining--;
                }
            }
        }
        else
        {
            remaining = 0;
            for (var i = 0; i < columns.Length; i++)
            {
                if (covered.Contains(i))
                {
                    columns[i] = saved[i];
                    remaining++;
                }
                else
                {
                    columns[i] = null;
                }
            }
        }

        return new ColumnNormalization(remaining, replaced, true);
    }

    private void RemoveDependents(object table, ColRefId?[] columns, int mode, (int Length, HashSet<int> Positions) chosen, ref int remaining)
    {
        for (var i = mode == DistinctMode ? 0 : chosen.Length; i < columns.Length; i++)
        {
            if (mode == DistinctMode && chosen.Positions.Contains(i))
            {
                continue;
            }

            if (columns[i] is { } column && IsFunctionallyDependent(table, column))
            {
                columns[i] = null;
                remaining--;
            }
        }
    }

    private (int Length, HashSet<int> Positions)? ChooseKey(GroupKeyGroup group, ColRefId?[] columns)
    {
        var found = false;
        var bestLength = columns.Length + 1;
        var bestPositions = new HashSet<int>();
        foreach (var key in group.Keys)
        {
            if (MatchKey(key, columns) is not { } match)
            {
                continue;
            }

            found = true;
            if (match.Length < bestLength || (match.Length == bestLength && match.Positions.Count < bestPositions.Count))
            {
                bestLength = match.Length;
                bestPositions = match.Positions;
            }
        }

        return found ? (bestLength, bestPositions) : null;
    }

    private (int Length, HashSet<int> Positions)? MatchKey(IReadOnlyList<ColRefId> key, ColRefId?[] columns)
    {
        var length = 0;
        var positions = new HashSet<int>();
        foreach (var keyColumn in key)
        {
            ColRefId? column = keyColumn;
            if (Equivalences is not null)
            {
                column = Representative(column);
            }

            if (IsConstant(column))
            {
                continue;
            }

            var position = Array.IndexOf(columns, column);
            if (position < 0)
            {
                return null;
            }

            positions.Add(position);
            length = Math.Max(length, position + 1);
        }

        return (length, positions);
    }
}
