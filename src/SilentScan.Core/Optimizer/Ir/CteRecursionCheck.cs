namespace SilentScan.Core.Optimizer.Ir;

public sealed record CteMember(int ColumnCount, IReadOnlyList<TypeInfo> ColumnTypes)
{
    public int RecursiveReferences { get; init; }

    public bool ReferenceCarriesHints { get; init; }

    public bool Grouped { get; init; }

    public bool Distinct { get; init; }

    public bool HasTop { get; init; }

    public bool HasOuterJoin { get; init; }

    public bool HasPivot { get; init; }

    public bool IsRecursive => RecursiveReferences > 0;
}

public sealed record CteFacts(IReadOnlyList<CteMember> Members)
{
    public bool NameRepeatedInList { get; init; }

    public bool InNestedList { get; init; }

    public bool BodyIsUnionAll { get; init; } = true;
}

public static class CteRecursionCheck
{
    public const int DuplicateName = 239;

    public const int NoAnchor = 246;

    public const int NotUnionAll = 252;

    public const int SecondReference = 253;

    public const int ColumnCountMismatch = 205;

    public const int TypeMismatch = 240;

    public const int MemberDoesNotReferenceCte = 247;

    public const int GroupedMember = 467;

    public const int DistinctMember = 460;

    public const int TopMember = 461;

    public const int OuterJoinMember = 462;

    public const int PivotMember = 4190;

    public const int HintOnRecursiveReference = 4150;

    public const int RecursiveInNestedList = 8768;

    private const byte UntypedXvt = 0x1f;

    public static int? FirstError(CteFacts facts)
    {
        ArgumentNullException.ThrowIfNull(facts);
        if (facts.NameRepeatedInList)
        {
            return DuplicateName;
        }

        var members = facts.Members;
        var recursive = members.Where(member => member.IsRecursive).ToList();
        if (recursive.Count == 0)
        {
            return null;
        }

        if (facts.InNestedList)
        {
            return RecursiveInNestedList;
        }

        foreach (var member in recursive)
        {
            if (member.ReferenceCarriesHints)
            {
                return HintOnRecursiveReference;
            }

            if (!facts.BodyIsUnionAll)
            {
                return NotUnionAll;
            }

            if (member.RecursiveReferences > 1)
            {
                return SecondReference;
            }
        }

        if (members[0].IsRecursive)
        {
            return NoAnchor;
        }

        var seenRecursive = false;
        foreach (var member in members)
        {
            seenRecursive |= member.IsRecursive;
            if (!seenRecursive)
            {
                continue;
            }

            if (!member.IsRecursive)
            {
                return MemberDoesNotReferenceCte;
            }

            if (MemberRestriction(member) is { } restriction)
            {
                return restriction;
            }
        }

        var anchor = members[0];
        foreach (var member in recursive)
        {
            if (member.ColumnCount != anchor.ColumnCount)
            {
                return ColumnCountMismatch;
            }

            for (var column = 0; column < anchor.ColumnCount; column++)
            {
                var candidate = member.ColumnTypes[column];
                if (candidate.Xvt != UntypedXvt && !TypeInfoEquality.IsEqual(anchor.ColumnTypes[column], candidate))
                {
                    return TypeMismatch;
                }
            }
        }

        return null;
    }

    private static int? MemberRestriction(CteMember member)
    {
        if (member.Grouped)
        {
            return GroupedMember;
        }

        if (member.Distinct)
        {
            return DistinctMember;
        }

        if (member.HasTop)
        {
            return TopMember;
        }

        if (member.HasOuterJoin)
        {
            return OuterJoinMember;
        }

        return member.HasPivot ? PivotMember : null;
    }
}
