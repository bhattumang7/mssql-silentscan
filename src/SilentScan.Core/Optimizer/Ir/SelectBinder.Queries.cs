namespace SilentScan.Core.Optimizer.Ir;

public sealed partial class SelectBinder
{
    internal bool MatchWithJoinChecked => session.Settings.ChecksGraphMatchWithJoin;

    internal bool UsesSetOrdering(SelectFrame frame) => !frame.HasParent && enclosing is null && query.ObjectKind == 0;

    internal bool DominantTypeOf(IReadOnlyList<AlgTypeInfo> inputs, IReadOnlyList<RuleConstant?> constants, DominantOperator current, bool setOrdering, out AlgTypeInfo result) =>
        DominantType.Derive(inputs, constants, current, false, true, session, out result, setOrdering, session.Settings.ComparesVectorsUnderInternalSecurity);

    internal bool NeedsConversion(TypeInfo source, TypeInfo target) => session.NeedsConversion(source, target, session.Settings.AnsiPaddingOn);

    internal bool CastColumn(BoundExpression element, CastTarget target) => derivation.CastColumn(element, target);

    internal UnionNameSpace UnionColumnsSpace(ColumnHash columns, IReadOnlyList<ValueReference> values) => new(lookup, columns, values);

    internal ColumnNameSpace DerivedSpace(ColumnNameSpace child, string name, IReadOnlyList<string>? columnNames, uint line) =>
        BoundDerivedTableNameSpace.Create(lookup, child, name, columnNames, line, session);
}
