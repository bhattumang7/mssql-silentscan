namespace SilentScan.Core.Optimizer.Ir;

public sealed record CteMember(int ColumnCount, IReadOnlyList<TypeInfo> ColumnTypes)
{
    public int RecursiveReferences { get; init; }

    public bool ReferenceCarriesHints { get; init; }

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
}
