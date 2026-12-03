using SilentScan.Core.Predicates;

namespace SilentScan.Core.Reporting;

internal static class ConfirmedSeekFilter
{
    public static IEnumerable<SargabilityFinding> Apply(IEnumerable<SargabilityFinding> findings) =>
        findings.Where(f => !LosesSeekOnlyOnAnIndex(f.Kind) || f.Indexed == true);

    public static IEnumerable<ExpressionDerivedFinding> Apply(IEnumerable<ExpressionDerivedFinding> findings) =>
        findings.Where(f => f.UnderlyingBaseColumns.Any(c => c.Indexed));

    private static bool LosesSeekOnlyOnAnIndex(SargabilityFindingKind kind) => kind is
        SargabilityFindingKind.FunctionWrappedColumn
        or SargabilityFindingKind.CastOrConvertOnColumn
        or SargabilityFindingKind.ColumnArithmetic
        or SargabilityFindingKind.LeadingWildcardLike
        or SargabilityFindingKind.RegexpPatternNoLiteralPrefix
        or SargabilityFindingKind.CaseFoldOnColumn
        or SargabilityFindingKind.DateFunctionOnColumn
        or SargabilityFindingKind.CharindexOrLeftOnColumn;
}
