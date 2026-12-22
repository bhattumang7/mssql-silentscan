using SilentScan.Core.Optimizer.Ir.Operators;

namespace SilentScan.Core.Optimizer.Ir;

public sealed partial class SelectBinder
{
    internal void ValidateNamespace(ColumnNameSpace? space)
    {
        if (space is null && HasErrors)
        {
            throw new EngineErrorException(session.Errors.Raised[0].Number);
        }
    }

    internal JoinNameSpace JoinSpaces(ColumnNameSpace? left, ColumnNameSpace? right, BoundJoinType type) =>
        new(lookup, left ?? throw new NotSupportedException("join of a missing name space"), right ?? throw new NotSupportedException("join of a missing name space"), (int)type);

    internal NameLookupScope CorrelatedScope(SelectFrame frame, byte flags57) =>
        new() { Session = lookup, NameSpace = frame.NameSpace, Parent = frame.Outer, Flags57 = flags57 };
}
